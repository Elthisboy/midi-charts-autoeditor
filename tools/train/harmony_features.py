"""
Harmony model, data: for every song with an official HARM2 (and a vocal stem), next to the vocal model's
features (_work/vocal/feats/<id>.npz: RMVPE salience + voicing + log-mel of the vocal stem with bleed)
one npz in _work/harmony/feats/<id>.npz, one row every 20 ms on the same frames:

    cqt   (n, 162) f16   log-CQT of the same audio, MIDI 34..88 at 3 bins per semitone (sees several voices)
    h1    (n,) i1        the melody: 0 none, 1..49 = MIDI 36..84, 50 spoken — HARM1 (or PART VOCALS)
    h2    (n,) i1        HARM2, same classes
    h3    (n,) i1        HARM3 (all 0 when the song has none)
    on    (n,) u1        bit 0: a HARM2 note starts, bit 1: a HARM3 note starts

CPU only (the GPU part, RMVPE, is already in the vocal features):

    python harmony_features.py [--threads 6] [--limit N]
"""
from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import vocal_features as vf  # noqa: E402
from library import LIB, WORK, TempoMap  # noqa: E402

OUT = WORK / "harmony" / "feats"
CQT_LO = 34                 # MIDI of the first bin (centre)
BPS = 3                     # bins per semitone
N_CQT = 54 * BPS            # MIDI 34..87 (+2/3)


def read_tracks(mid_path: Path) -> dict:
    """{name: [(start ms, end ms, midi, lyric)]} for PART VOCALS / HARM1 / HARM2 / HARM3."""
    import mido
    mid = mido.MidiFile(str(mid_path), clip=True)
    tempos = []
    for i, tr in enumerate(mid.tracks):
        name = next((m.name for m in tr if m.type == "track_name"), "")
        if i == 0 or name in ("", "TEMPO TRACK"):
            t = 0
            for m in tr:
                t += m.time
                if m.type == "set_tempo":
                    tempos.append((t, int(m.tempo)))
    tempos = sorted(set(tempos)) or [(0, 500_000)]
    if tempos[0][0] != 0:
        tempos.insert(0, (0, tempos[0][1]))
    tm = TempoMap(mid.ticks_per_beat, tempos)
    out = {}
    for tr in mid.tracks:
        name = next((m.name for m in tr if m.type == "track_name"), "")
        if name not in ("PART VOCALS", "HARM1", "HARM2", "HARM3"):
            continue
        t, on, lyr, notes = 0, {}, {}, []
        for m in tr:
            t += m.time
            if m.type in ("lyrics", "text") and not m.text.startswith("["):
                lyr[t] = m.text.strip()
            elif m.type == "note_on" and m.velocity > 0:
                on[m.note] = t
            elif m.type in ("note_off", "note_on"):
                s = on.pop(m.note, None)
                if s is not None and vf.LO <= m.note <= vf.HI and t > s:
                    notes.append((s, t, m.note))
        out[name] = [(float(tm.ms(s)), float(tm.ms(e)), n, lyr.get(s, "")) for s, e, n in sorted(notes)]
    return out


def rows() -> list[dict]:
    man = {r["id"]: r for r in json.loads((WORK / "manifest.json").read_text(encoding="utf-8")) if "error" not in r}
    out = []
    for r in vf.rows():
        if man.get(r["id"], {}).get("vocals", {}).get("HARM2", 0) > 50 and (WORK / "vocal" / "feats" / f"{r['id']}.npz").exists():
            out.append(r)
    return out


def cqt(y: np.ndarray, n: int) -> np.ndarray:
    import librosa
    fmin = librosa.midi_to_hz(CQT_LO - 1.0 / BPS)          # bin centres every 1/3 semitone, MIDI 34 in the middle bin
    c = np.abs(librosa.cqt(y, sr=vf.SR, hop_length=vf.HOP, fmin=fmin, n_bins=N_CQT, bins_per_octave=12 * BPS)).T
    c = np.log(c + 1e-4).astype(np.float32)
    c = c[:n]
    return np.pad(c, ((0, n - len(c)), (0, 0)), constant_values=np.log(1e-4)).astype(np.float16)


def one(r: dict) -> dict:
    sid = r["id"]
    x = np.load(WORK / "vocal" / "feats" / f"{sid}.npz")
    n = len(x["x"])
    v, _notes, k = vf.decode(r)                               # the same audio (same bleed) as the vocal features
    import pickle
    song = pickle.loads((WORK / "charts" / f"{sid}.pkl").read_bytes())
    tr = read_tracks(LIB / song["folder"] / "notes.mid")
    lead = tr.get("HARM1") or tr.get("PART VOCALS") or []
    h1, _ = vf.targets(lead, n)
    h2, o2 = vf.targets(tr.get("HARM2", []), n)
    h3, o3 = vf.targets(tr.get("HARM3", []), n)
    on = ((o2 & 1) | ((o3 & 1) << 1)).astype(np.uint8)
    np.savez(OUT / f"{sid}.npz", cqt=cqt(v, n), h1=h1, h2=h2, h3=h3, on=on)
    return {"id": sid, "split": r["split"], "frames": n, "h2": len(tr.get("HARM2", [])), "h3": len(tr.get("HARM3", [])), "bleed": round(k, 3)}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--threads", type=int, default=6)
    ap.add_argument("--limit", type=int, default=0)
    args = ap.parse_args()
    OUT.mkdir(parents=True, exist_ok=True)
    todo = rows()
    log = WORK / "harmony" / "index.jsonl"
    done = set()
    if log.exists():
        done = {json.loads(l)["id"] for l in log.read_text(encoding="utf-8").splitlines() if l.strip()}
    todo = [r for r in todo if r["id"] not in done]
    if args.limit:
        todo = todo[:args.limit]
    print(f"{len(todo)} canciones por hacer ({len(done)} ya hechas)", flush=True)
    t0 = time.time()
    from concurrent.futures import ThreadPoolExecutor, as_completed
    with ThreadPoolExecutor(args.threads) as pool, log.open("a", encoding="utf-8") as f:
        futs = {pool.submit(one, r): r for r in todo}
        for i, fu in enumerate(as_completed(futs)):
            try:
                info = fu.result()
            except Exception as e:                       # noqa: BLE001
                info = {"id": futs[fu]["id"], "error": f"{type(e).__name__}: {e}"}
            f.write(json.dumps(info) + "\n")
            f.flush()
            if i % 25 == 0:
                el = time.time() - t0
                print(f"{i + 1}/{len(todo)}  {el / 60:.1f} min", flush=True)
    print(f"done {len(todo)} in {(time.time() - t0) / 60:.1f} min", flush=True)


if __name__ == "__main__":
    main()
