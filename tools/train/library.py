"""
Reading the Clone Hero library as training material for our own models.

Everything here READS the library (Documents\\Clone Hero\\Songs by default, TRAIN_LIB to
change it) and writes only under tools/train/_work (TRAIN_WORK). The library is never modified.

A song becomes a dict (see read_song):
    id, folder (relative to the library), ini (song.ini keys), audio (stem name → file name),
    tpb, tempos [(tick, µs per beat)], sigs [(tick, num, den)], sections [(tick, name)],
    parts {"guitar"|"bass"|"keys"|"drums"|"rhythm": {"expert"|"hard"|"medium"|"easy": Notes}},
    vocals {"PART VOCALS"|"HARM1"|…: Notes with lane = MIDI pitch}, phrases {track: [(tick, end)]}
Notes is a numpy structured array: start, end (ticks), lane (0-4 colours, 7 open; vocals: pitch), flags.
Positions are in TICKS: tick / tpb is the beat, exact and independent of the tempo.
"""
from __future__ import annotations

import hashlib
import os
import re
from pathlib import Path

import numpy as np


def _documents() -> Path:
    try:
        import winreg
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders") as k:
            return Path(os.path.expandvars(winreg.QueryValueEx(k, "Personal")[0]))
    except (ImportError, OSError):
        return Path.home() / "Documents"


LIB = Path(os.environ.get("TRAIN_LIB") or _documents() / "Clone Hero" / "Songs")
WORK = Path(os.environ.get("TRAIN_WORK", Path(__file__).resolve().parent / "_work"))
BENCH = Path(__file__).resolve().parents[1] / "bench"

PARTS = {"PART GUITAR": "guitar", "PART BASS": "bass", "PART KEYS": "keys", "PART DRUMS": "drums",
         "PART RHYTHM": "rhythm", "T1 GEMS": "guitar"}
VOCAL_TRACKS = ("PART VOCALS", "HARM1", "HARM2", "HARM3")
DIFFS = ("expert", "hard", "medium", "easy")
BASE = {"easy": 60, "medium": 72, "hard": 84, "expert": 96}

# flags of a note
F_HOPO, F_STRUM, F_TAP, F_TOM, F_2X, F_SP, F_SOLO = 1, 2, 4, 8, 16, 32, 64

NOTE = np.dtype([("start", "<i4"), ("end", "<i4"), ("lane", "i1"), ("flags", "u1")])

AUDIO_EXT = (".ogg", ".opus", ".mp3", ".wav", ".flac")


def song_id(folder: Path) -> str:
    rel = folder.relative_to(LIB).as_posix().lower()
    return hashlib.sha1(rel.encode("utf-8")).hexdigest()[:12]


def scan(lib: Path = LIB) -> list[Path]:
    """Every song folder with a notes.mid (the 19 .chart-only songs are left out for now)."""
    return sorted(p.parent for p in lib.rglob("notes.mid"))


def read_ini(folder: Path) -> dict[str, str]:
    ini = folder / "song.ini"
    out: dict[str, str] = {}
    if not ini.exists():
        return out
    for raw in (ini.read_bytes().decode("utf-8", errors="strict") if _is_utf8(ini) else
                ini.read_bytes().decode("latin-1")).splitlines():
        if "=" in raw and not raw.lstrip().startswith(("[", ";", "#")):
            k, v = raw.split("=", 1)
            out[k.strip().lower()] = v.strip()
    return out


def _is_utf8(p: Path) -> bool:
    try:
        p.read_bytes().decode("utf-8")
        return True
    except UnicodeDecodeError:
        return False


def audio_files(folder: Path) -> dict[str, str]:
    """Stem name (lower case, «drums_1», «rhythm», «song»…) → file name; previews and crowd left out."""
    out: dict[str, str] = {}
    for p in sorted(folder.iterdir()):
        if p.suffix.lower() in AUDIO_EXT:
            stem = p.stem.lower()
            if stem.startswith("preview") or stem == "crowd":
                continue
            out.setdefault(stem, p.name)
    return out


def _spans(on_off: list[tuple[int, int]]):
    """Sorted (start, end) spans → function tick → inside any span."""
    if not on_off:
        return lambda t: False
    starts = np.array([a for a, _ in on_off])
    ends = np.array([max(b, a + 1) for a, b in on_off])
    order = np.argsort(starts)
    starts, ends = starts[order], np.maximum.accumulate(ends[order])

    def inside(t: int) -> bool:
        i = np.searchsorted(starts, t, side="right") - 1
        return bool(i >= 0 and t < ends[i])
    return inside


def _pairs(track) -> tuple[list[tuple[int, int, int, int]], list[tuple[int, str]]]:
    """(start, end, note, velocity) of every MIDI note of a track + its text events (tick, text)."""
    t, on, notes, texts = 0, {}, [], []
    for m in track:
        t += m.time
        if m.type == "note_on" and m.velocity > 0:
            if m.note in on:                       # re-struck before its off: close the old one here
                s, v = on.pop(m.note)
                notes.append((s, t, m.note, v))
            on[m.note] = (t, m.velocity)
        elif m.type in ("note_off", "note_on"):
            s = on.pop(m.note, None)
            if s is not None:
                notes.append((s[0], t, m.note, s[1]))
        elif m.type in ("text", "lyrics", "marker"):
            texts.append((t, m.text))
    return notes, texts


def _gems(notes, texts, part: str) -> dict[str, np.ndarray]:
    drums = part == "drums"
    opens = any("ENHANCED_OPENS" in x for _, x in texts)
    tap = _spans([(s, e) for s, e, n, _ in notes if n == 104])
    sp = _spans([(s, e) for s, e, n, _ in notes if n == 116])
    solo = _spans([(s, e) for s, e, n, _ in notes if n == 103])
    toms = {lane: _spans([(s, e) for s, e, n, _ in notes if n == marker])
            for lane, marker in ((2, 110), (3, 111), (4, 112))} if drums else {}
    out = {}
    for diff, base in BASE.items():
        hopo = _spans([(s, e) for s, e, n, _ in notes if n == base + 5]) if not drums else None
        strum = _spans([(s, e) for s, e, n, _ in notes if n == base + 6]) if not drums else None
        rows = []
        for s, e, n, _ in notes:
            lane = n - base
            flags = 0
            if 0 <= lane <= 4:
                pass
            elif drums and diff == "expert" and n == 95:
                lane, flags = 0, F_2X
            elif not drums and opens and lane == -1:
                lane = 7
            else:
                continue
            if drums:
                if lane in toms and toms[lane](s):
                    flags |= F_TOM
            else:
                if hopo(s):
                    flags |= F_HOPO
                if strum(s):
                    flags |= F_STRUM
                if tap(s):
                    flags |= F_TAP
            if sp(s):
                flags |= F_SP
            if solo(s):
                flags |= F_SOLO
            rows.append((s, e, lane, flags))
        if rows:
            a = np.array(sorted(rows), dtype=NOTE)
            out[diff] = a
    return out


def read_song(folder: Path) -> dict:
    import mido
    mid = mido.MidiFile(str(folder / "notes.mid"), clip=True)
    tempos, sigs, sections = [], [], []
    parts, vocals, phrases = {}, {}, {}
    for i, tr in enumerate(mid.tracks):
        name = next((m.name for m in tr if m.type == "track_name"), "")
        t = 0
        if i == 0 or name in ("", "TEMPO TRACK"):
            for m in tr:
                t += m.time
                if m.type == "set_tempo":
                    tempos.append((t, int(m.tempo)))
                elif m.type == "time_signature":
                    sigs.append((t, m.numerator, m.denominator))
        notes, texts = _pairs(tr)
        if name == "EVENTS":
            for tick, x in texts:
                sec = re.match(r"^\[\s*(?:section|prc)[\s_]+(.+?)\s*\]$", x.strip(), re.I)
                if sec:
                    sections.append((tick, sec.group(1).replace("_", " ")))
        elif name in PARTS and PARTS[name] not in parts:
            gems = _gems(notes, texts, PARTS[name])
            if gems:
                parts[PARTS[name]] = gems
        elif name in VOCAL_TRACKS:
            rows = [(s, e, n, 0) for s, e, n, _ in notes if 36 <= n <= 84]
            if rows:
                vocals[name] = np.array(sorted(rows), dtype=NOTE)
                phrases[name] = sorted((s, e) for s, e, n, _ in notes if n in (105, 106))
    tempos = sorted(set(tempos)) or [(0, 500_000)]
    if tempos[0][0] != 0:
        tempos.insert(0, (0, tempos[0][1]))
    return {
        "id": song_id(folder), "folder": folder.relative_to(LIB).as_posix(), "ini": read_ini(folder),
        "audio": audio_files(folder), "tpb": mid.ticks_per_beat, "tempos": tempos,
        "sigs": sorted(set(sigs)) or [(0, 4, 4)], "sections": sorted(sections),
        "parts": parts, "vocals": vocals, "phrases": phrases,
    }


# ── time ──────────────────────────────────────────────────────────────────

class TempoMap:
    """ticks ↔ ms for one song."""

    def __init__(self, tpb: int, tempos: list[tuple[int, int]]):
        self.tpb = tpb
        self.ticks = np.array([t for t, _ in tempos], dtype=np.float64)
        self.us = np.array([u for _, u in tempos], dtype=np.float64)
        seg = np.diff(self.ticks) * self.us[:-1] / 1000.0 / tpb
        self.ms0 = np.concatenate([[0.0], np.cumsum(seg)])

    def ms(self, tick):
        tick = np.asarray(tick, dtype=np.float64)
        i = np.clip(np.searchsorted(self.ticks, tick, side="right") - 1, 0, len(self.ticks) - 1)
        return self.ms0[i] + (tick - self.ticks[i]) * self.us[i] / 1000.0 / self.tpb

    def tick(self, ms):
        ms = np.asarray(ms, dtype=np.float64)
        i = np.clip(np.searchsorted(self.ms0, ms, side="right") - 1, 0, len(self.ms0) - 1)
        return self.ticks[i] + (ms - self.ms0[i]) * 1000.0 * self.tpb / self.us[i]

    def ms_per_beat(self, tick):
        tick = np.asarray(tick, dtype=np.float64)
        i = np.clip(np.searchsorted(self.ticks, tick, side="right") - 1, 0, len(self.ticks) - 1)
        return self.us[i] / 1000.0


def bar_starts(song: dict, end_tick: int) -> np.ndarray:
    """Ticks of every bar line up to end_tick, following the time signatures."""
    tpb, sigs = song["tpb"], list(song["sigs"])
    if sigs[0][0] != 0:
        sigs.insert(0, (0, 4, 4))
    out, tick, k = [], 0.0, 0
    while tick <= end_tick:
        while k + 1 < len(sigs) and sigs[k + 1][0] <= tick + 1e-6:
            k += 1
        _, num, den = sigs[k]
        out.append(tick)
        tick += tpb * num * 4.0 / den
    return np.array(out)


# ── splits ────────────────────────────────────────────────────────────────

def bench_songs() -> set[str]:
    """Folder names of the songs our benches score on: never trained on (none without tools/bench)."""
    names: set[str] = set()
    for f in ("common.py", "bass_bench.py"):
        if not (BENCH / f).exists():
            continue
        text = (BENCH / f).read_text(encoding="utf-8")
        for block in re.findall(r"^(?:SONGS|CUMBIA|ROCK_AND_ROLL)\s*=\s*\[\s*\n(.*?)^\]", text, re.S | re.M):
            names.update(re.findall(r'"([^"]+)"', block))
    return names


def split_of(song: dict, bench: set[str]) -> str:
    """test = bench songs + 8 % of the artists; val = another 4 % of the artists; train = the rest.
    Split by artist so the same band's charting style is not on both sides."""
    folder = song["folder"]
    if Path(folder).name in bench:
        return "test"
    artist = (song["ini"].get("artist") or Path(folder).name.split(" - ")[0]).strip().lower()
    h = int(hashlib.sha1(artist.encode("utf-8")).hexdigest()[:8], 16) % 100
    return "test" if h < 8 else "val" if h < 12 else "train"
