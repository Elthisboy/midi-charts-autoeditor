"""
Benchmark of the vocal AI pipeline against real charts.

    bench.py scan   --library "D:\\...\\Songs" [--max 50]
        lists song folders that have a vocal stem and a PART VOCALS with lyrics
    bench.py run    --workdir <dir> --lang en <song folder> [<song folder> ...]
        extracts the lyrics from notes.mid (one line per phrase), runs the
        pipeline on the vocal stem (read-only: nothing is written into the song
        folder), compares the generated notes with the chart and prints a table.
    bench.py report --workdir <dir>
        re-prints the last results (results.json in each song's work dir)

Metrics per song: syllable onsets within ±80 ms, ±150 ms, median |Δ onset|,
median signed Δ, exact pitch %, pitch % ignoring octave, note count ratio.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import statistics
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
VOCAL_STEMS = ["vocals.ogg", "vocals_1.ogg", "vocals.wav", "vocals.opus", "vocals.mp3"]


# ── chart reading ─────────────────────────────────────────────────────────

def read_chart(mid_path: Path, track: str = "PART VOCALS"):
    """PART VOCALS (or HARM1/2/3) → (notes [(start_s, end_s, midi, text)], phrases [(start_s, end_s)])."""
    import mido
    mf = mido.MidiFile(str(mid_path), clip=True)
    tpq = mf.ticks_per_beat
    # tempo map from every track (merged, absolute ticks)
    tempos = []
    for tr in mf.tracks:
        t = 0
        for msg in tr:
            t += msg.time
            if msg.type == "set_tempo":
                tempos.append((t, msg.tempo))
    tempos.sort()
    if not tempos or tempos[0][0] > 0:
        tempos.insert(0, (0, 500000))
    # cumulative seconds at each tempo change
    cum = []
    sec = 0.0
    for i, (tick, tempo) in enumerate(tempos):
        if i > 0:
            ptick, ptempo = tempos[i - 1]
            sec += (tick - ptick) * ptempo / 1e6 / tpq
        cum.append((tick, tempo, sec))

    def to_s(tick):
        lo, hi = 0, len(cum) - 1
        while lo < hi:
            mid = (lo + hi + 1) // 2
            if cum[mid][0] <= tick:
                lo = mid
            else:
                hi = mid - 1
        t0, tempo, s0 = cum[lo]
        return s0 + (tick - t0) * tempo / 1e6 / tpq

    vocals = None
    for tr in mf.tracks:
        name = next((m.name for m in tr if m.type == "track_name"), "")
        if name.strip().upper() == track.upper():
            vocals = tr
            break
    if vocals is None:
        return None
    notes, phrases, lyrics = [], [], {}
    open_notes = {}
    t = 0
    for msg in vocals:
        t += msg.time
        if msg.type in ("lyrics", "text"):
            lyrics.setdefault(t, []).append(msg.text)
        elif msg.type == "note_on" and msg.velocity > 0:
            open_notes[msg.note] = t
        elif msg.type == "note_off" or (msg.type == "note_on" and msg.velocity == 0):
            st = open_notes.pop(msg.note, None)
            if st is None:
                continue
            if 36 <= msg.note <= 84:
                notes.append((st, t, msg.note))
            elif msg.note in (105, 106):
                phrases.append((to_s(st), to_s(t)))
    result = []
    for st, en, p in sorted(notes):
        texts = lyrics.get(st) or lyrics.get(st + 1) or lyrics.get(st - 1) or [""]
        result.append((to_s(st), to_s(en), p, texts[0]))
    return result, sorted(phrases)


def chart_lyrics_lines(notes, phrases):
    """One line per phrase from the chart's syllables (game markup removed)."""
    lines = []
    for ps, pe in phrases:
        syls = [n for n in notes if ps - 0.001 <= n[0] < pe + 0.001]
        words, cur = [], ""
        for _, _, _, text in syls:
            t = text.strip()
            if not t or t in ("+", "#", "^"):
                continue
            t = t.replace("=", "-").replace("§", " ")
            t = re.sub(r"[#^*%$/]", "", t)
            if t.endswith("-"):
                cur += t[:-1]
                continue
            cur += t
            if cur.strip():
                words.append(cur.strip())
            cur = ""
        if cur.strip():
            words.append(cur.strip())
        if words:
            lines.append(" ".join(words))
    return lines


# ── scan ─────────────────────────────────────────────────────────────────

def cmd_scan(args):
    lib = Path(args.library)
    found = 0
    for mid in lib.rglob("notes.mid"):
        folder = mid.parent
        stem, is_vocals = pick_audio(folder)
        if stem is None:
            continue
        try:
            chart = read_chart(mid)
        except Exception as e:  # noqa: BLE001
            print(f"? {folder}  ({e})")
            continue
        if not chart:
            continue
        notes, phrases = chart
        if len(notes) < 40 or not phrases:
            continue
        with_text = sum(1 for n in notes if n[3].strip())
        if with_text < len(notes) * 0.8:
            continue
        print(f"{len(notes):5d} notas {len(phrases):4d} frases  {'voz ' if is_vocals else 'mix '} {folder}")
        found += 1
        if args.max and found >= args.max:
            break


# ── run ──────────────────────────────────────────────────────────────────

def venv_python() -> str:
    p = Path(os.environ.get("LOCALAPPDATA", "")) / "MidiLyricEditor" / "ai" / ".venv" / "Scripts" / "python.exe"
    return str(p) if p.exists() else sys.executable


def is_silent(path: Path) -> bool:
    """Dummy stems (some charts ship near-empty vocals.ogg) count as missing: fewer than
    5 % of one-second blocks above -50 dBFS."""
    try:
        import numpy as np
        import soundfile as sf
        loud = total = 0
        with sf.SoundFile(str(path)) as f:
            for block in f.blocks(blocksize=f.samplerate, dtype="float32", always_2d=True):
                m = block.mean(axis=1)
                total += 1
                if np.sqrt(float((m * m).mean()) + 1e-12) > 10 ** (-50 / 20):
                    loud += 1
        return total == 0 or loud < 0.05 * total
    except Exception:
        return False


def pick_audio(folder: Path):
    """(path, is_vocals): the vocal stem if it has sound, else the full mix for separation."""
    stem = next((folder / s for s in VOCAL_STEMS if (folder / s).exists()), None)
    if stem is not None and not is_silent(stem):
        return stem, True
    mix = next((folder / s for s in ("song.ogg", "song.wav", "song.opus", "song.mp3") if (folder / s).exists()), None)
    if mix is not None:
        return mix, False
    return None, False


def run_pipeline(stem: Path, lyrics: Path, lang: str, work: Path, extra: list[str], is_vocals: bool = True):
    cmd = [venv_python(), str(HERE / "vocalai.py"), "run", "--audio", str(stem), *(["--is-vocals"] if is_vocals else []),
           "--lyrics", str(lyrics), "--lang", lang, "--workdir", str(work), *extra]
    t0 = time.time()
    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    last = {}
    for line in proc.stdout.splitlines():
        try:
            last = json.loads(line)
        except Exception:
            pass
    if proc.returncode != 0 or "error" in last:
        print(proc.stderr[-3000:])
        raise RuntimeError(last.get("error", f"exit {proc.returncode}"))
    return last, time.time() - t0


def match_notes(ref, gen, tol):
    """Monotonic greedy match of generated onsets to reference onsets (same text order not required)."""
    matched = []
    j = 0
    gen_sorted = sorted(gen, key=lambda n: n["start"])
    for r in ref:
        best, best_d = None, None
        k = j
        while k < len(gen_sorted) and gen_sorted[k]["start"] < r[0] + tol:
            d = abs(gen_sorted[k]["start"] - r[0])
            if d <= tol and (best_d is None or d < best_d):
                best, best_d = k, d
            k += 1
        if best is not None:
            matched.append((r, gen_sorted[best]))
            j = best + 1
        else:
            matched.append((r, None))
    return matched


def evaluate(chart_notes, gen):
    ref = [n for n in chart_notes if n[3].strip() and n[3].strip() not in ("+",)]
    gen = [g for g in gen if g.get("text") != "+"]
    m80 = match_notes(ref, gen, 0.08)
    m150 = match_notes(ref, gen, 0.15)
    m300 = match_notes(ref, gen, 0.3)
    hits80 = sum(1 for r, g in m80 if g)
    hits150 = sum(1 for r, g in m150 if g)
    deltas = [g["start"] - r[0] for r, g in m300 if g]
    pitch_ok = sum(1 for r, g in m150 if g and g["midi"] == r[2])
    pitch_oct = sum(1 for r, g in m150 if g and (g["midi"] - r[2]) % 12 == 0)
    return {
        "ref_notes": len(ref), "gen_notes": len(gen),
        "onset80": hits80 / max(1, len(ref)), "onset150": hits150 / max(1, len(ref)),
        "median_abs_ms": (statistics.median(abs(d) for d in deltas) * 1000) if deltas else None,
        "median_signed_ms": (statistics.median(deltas) * 1000) if deltas else None,
        "pitch_exact": pitch_ok / max(1, hits150), "pitch_octave": pitch_oct / max(1, hits150),
        "count_ratio": len(gen) / max(1, len(ref)),
    }


def cmd_run(args):
    work_root = Path(args.workdir)
    work_root.mkdir(parents=True, exist_ok=True)
    rows = []
    for song in args.songs:
        folder = Path(song)
        mid = folder / "notes.mid"
        stem, is_vocals = pick_audio(folder)
        if stem is None or not mid.exists():
            print(f"skip {folder}: sin notes.mid o audio")
            continue
        chart = read_chart(mid)
        if not chart:
            print(f"skip {folder}: sin PART VOCALS")
            continue
        notes, phrases = chart
        lines = chart_lyrics_lines(notes, phrases)
        work = work_root / re.sub(r"[^\w.-]+", "_", folder.name)[:80]
        work.mkdir(parents=True, exist_ok=True)
        lyrics = work / "lyrics.txt"
        lyrics.write_text("\n".join(lines), encoding="utf-8")
        print(f"→ {folder.name}: {len(notes)} notas, {len(lines)} frases ({'pista de voz' if is_vocals else 'separando de ' + stem.name})…", flush=True)
        try:
            last, secs = run_pipeline(stem, lyrics, args.lang, work, args.extra.split(), is_vocals)
        except Exception as e:  # noqa: BLE001
            print(f"  ERROR {e}")
            continue
        result = json.load(open(last["out"], encoding="utf-8"))
        gen = result["notes"]
        ev = evaluate(notes, gen)
        ev.update({"song": folder.name, "seconds": round(secs, 1)})
        json.dump(ev, open(work / "results.json", "w", encoding="utf-8"), indent=1)
        rows.append(ev)
        print_row(ev)
        for k, h in enumerate(result.get("harmonies", [])):
            track = "HARM2" if k == 0 else "HARM3"
            chart_h = read_chart(mid, track)
            print(f"  coros {k + 1}: detectados={h.get('detected')} cobertura={h.get('coverage')} {h.get('stats')}")
            if chart_h and chart_h[0]:
                hn = [dict(x, text=x["text"] or "?") for x in h.get("notes", [])]
                evh = evaluate(chart_h[0], hn)
                evh.update({"song": f"{folder.name} [{track}]", "seconds": 0})
                json.dump(evh, open(work / f"results_{track.lower()}.json", "w", encoding="utf-8"), indent=1)
                print_row(evh)
            else:
                print(f"    (el chart no tiene {track})")
    print_table(rows)


def print_row(ev):
    ma = f"{ev['median_abs_ms']:.0f}" if ev["median_abs_ms"] is not None else "-"
    ms = f"{ev['median_signed_ms']:+.0f}" if ev["median_signed_ms"] is not None else "-"
    print(f"  ±80ms {ev['onset80']*100:5.1f}%  ±150ms {ev['onset150']*100:5.1f}%  |Δ| {ma:>4} ms  Δ {ms:>5} ms  "
          f"tono {ev['pitch_exact']*100:5.1f}%  8va {ev['pitch_octave']*100:5.1f}%  "
          f"n {ev['gen_notes']}/{ev['ref_notes']} ({ev['count_ratio']:.2f})  {ev['seconds']}s")


def print_table(rows):
    if not rows:
        return
    print("\n" + "=" * 100)
    for ev in rows:
        print(f"{ev['song'][:40]:40s}", end="")
        print_row(ev)
    n = len(rows)
    print("-" * 100)
    print(f"{'MEDIA (' + str(n) + ')':40s}"
          f"  ±80ms {100*sum(r['onset80'] for r in rows)/n:5.1f}%  ±150ms {100*sum(r['onset150'] for r in rows)/n:5.1f}%"
          f"  tono {100*sum(r['pitch_exact'] for r in rows)/n:5.1f}%  8va {100*sum(r['pitch_octave'] for r in rows)/n:5.1f}%")


def cmd_report(args):
    rows = []
    for rj in sorted(Path(args.workdir).glob("*/results.json")):
        rows.append(json.load(open(rj, encoding="utf-8")))
    print_table(rows)


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("scan")
    p.add_argument("--library", required=True)
    p.add_argument("--max", type=int, default=0)
    p = sub.add_parser("run")
    p.add_argument("--workdir", required=True)
    p.add_argument("--lang", default="en")
    p.add_argument("--extra", default="", help="extra args for vocalai.py run, e.g. \"--align-model X\"")
    p.add_argument("songs", nargs="+")
    p = sub.add_parser("report")
    p.add_argument("--workdir", required=True)
    args = ap.parse_args()
    {"scan": cmd_scan, "run": cmd_run, "report": cmd_report}[args.cmd](args)


if __name__ == "__main__":
    main()
