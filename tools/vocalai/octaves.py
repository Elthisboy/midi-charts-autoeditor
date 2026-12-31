"""
The octave of the melody, checked on the voice. The two models of the ensemble (vocal_charter.py) may disagree by
an octave on the same stretch; their mean is then on the edge and a few syllables, or half of one, end 12 semitones
too high. slides.py draws that as a ramp of an octave.

A stretch goes down only when its neighbours, the voice and the models agree that it should (EVIDENCE): the pitch
detector alone is not enough, in falsetto it is the detector that hears an octave low. 52 songs with their official
chart (24 of them never looked at before): 70 notes moved to the right octave and 6 away from it.

2651 official charts, 206 000 slides: 0.2 % are of an octave, 0.5 % repeat the pitch of the note before (0.02 % without
a gap between them): an octave inside a syllable has to be heard, and a «+» stuck to its own pitch is no slide.

    settle(notes, voice, doubt)   one voice, in place → the notes that changed octave
    tidy(notes, moved)            joins the «+» that ended at the pitch of their note, in place → how many
    review(data, work, f0, wav)   every voice of a vocalai.json: melody, harmonies and the singers of a duet
"""
from __future__ import annotations

import json
from collections import Counter
from pathlib import Path

import numpy as np

CONF, LEVEL_DB = 0.5, -45.0
OFF = 2.0                 # a note this far (st) from what is sung, octaves aside, is not compared with it
NEAR = 1.5                # notes further apart (s) than this are not neighbours
STEP = 5                  # a note without a clear pitch goes with the one before it when it is this close (st)
LEAP = (11, 13)           # semitones of a slide that has to be heard to be one
NOT_THERE = -8.0          # harmonics (dB) of a pitch that is not sung: the voice is an octave above it
EVIDENCE = 1.5            # doubt of the models (log odds) + ODD × harmonics (dB) it takes to go down an octave…
SURE = 3.0                # …when only one side of the stretch says so
ODD = 0.4
CAP_DB = 15.0             # one loud harmonic does not decide alone
GLUED = 0.125             # the gap slides.py may have left between a note and its «+» (s)
SR, FRAME = 16000, 2048


class Voice:
    """What is sung: the pitch detector's curve and, when there is a wav, its harmonics."""

    def __init__(self, f0: dict, wav: Path | None = None):
        hz, conf, db = (np.asarray(f0[k], dtype=np.float64) for k in ("hz", "conf", "db"))
        self.hop = float(f0["hop_ms"]) / 1000.0
        sung = (hz > 0) & (conf >= CONF) & (db >= LEVEL_DB)
        self.midi = np.where(sung, 69 + 12 * np.log2(np.maximum(hz, 1e-6) / 440.0), np.nan)
        self.wav, self._y = wav, None

    def pitch(self, x: dict) -> float | None:
        y = self.midi[int(x["start"] / self.hop):int(x["end"] / self.hop) + 1]
        y = y[~np.isnan(y)]
        return float(np.median(y)) if len(y) >= 5 else None

    def octaves(self, x: dict) -> int | None:
        """How many octaves the note is written above what is sung; None = they are not the same note."""
        p = self.pitch(x)
        if p is None:
            return None
        k = round((x["midi"] - p) / 12)
        return k if abs(x["midi"] - p - 12 * k) <= OFF else None

    def travels(self, a: dict, b: dict) -> bool:
        """The voice goes from the pitch of a to the pitch of b, not only the notes."""
        p, q = self.pitch(a), self.pitch(b)
        return p is not None and q is not None and abs((q - p) - (b["midi"] - a["midi"])) <= 4

    def odd_db(self, x: dict, low: float) -> float | None:
        """Harmonics 1, 3, 5 of the pitch low against 2, 4, 6 (dB): the odd ones are only there when low is what is
        sung; an octave higher has none of them."""
        if self._y is None:
            try:
                import soundfile as sf
                import soxr
                y, sr = sf.read(str(self.wav), dtype="float32", always_2d=True)
                y = y.mean(axis=1)
                self._y = np.pad(soxr.resample(y, sr, SR) if sr != SR else y, FRAME // 2)
            except Exception:  # noqa: BLE001  (no wav: the models decide)
                self._y = np.zeros(0, np.float32)
        f, hz = 440.0 * 2 ** ((low - 69) / 12), SR / (4 * FRAME)
        win, out = np.hanning(FRAME), []
        for t in np.arange(x["start"] + 0.01, max(x["start"] + 0.011, x["end"] - 0.01), 0.01):
            s = self._y[int(t * SR):int(t * SR) + FRAME]
            if len(s) < FRAME:
                break
            spec = np.abs(np.fft.rfft(s * win, 4 * FRAME))

            def level(h):
                c = f * h / hz
                r = max(2.0, c * 0.03 / h ** 0.5)
                return spec[int(c - r):int(c + r) + 2].max() if c + r + 2 < len(spec) else 0.0
            odd, even = (np.sqrt(sum(level(h) ** 2 for h in hs)) for hs in ((1, 3, 5), (2, 4, 6)))
            out.append(20 * np.log10((odd + 1e-6) / (even + 1e-6)))
        return float(np.median(out)) if out else None


def doubt_of(each: np.ndarray | None, frame_s: float, lo: int):
    """each: the sung pitches of every model of the ensemble (models, frames, pitches from lo up). → a function
    note → log odds of the octave below for the model that believes in it most."""
    def doubt(x: dict) -> float:
        i, p = int(x["start"] / frame_s), int(x["midi"]) - lo
        if each is None or p < 12 or p >= each.shape[2] or i >= each.shape[1]:
            return 0.0
        y = each[:, i:max(i + 1, int(x["end"] / frame_s))].astype(np.float64).mean(axis=1)
        return float(np.log((y[:, p - 12] + 1e-3) / (y[:, p] + 1e-3)).max())
    return doubt


def is_slide(x: dict) -> bool:
    return str(x.get("text", "")).startswith("+")


def leaps(a: dict, b: dict) -> bool:
    return LEAP[0] <= abs(b["midi"] - a["midi"]) <= LEAP[1]


def _proof(run: list[dict], voice: Voice, doubt) -> float:
    """How sure it is that these notes are an octave too high: > 0 yes, < 0 no."""
    odd = [o for x in run if (o := voice.odd_db(x, x["midi"] - 12 * max(1, voice.octaves(x) or 1))) is not None]
    return (float(np.mean([doubt(x) for x in run])) if doubt else 0.0) + ODD * float(np.clip(np.median(odd), -CAP_DB, CAP_DB) if odd else 0.0)


def _inside(notes: list[dict], voice: Voice | None, doubt, low: int, high: int) -> list[dict]:
    """An octave between two notes of a syllable that the voice does not sing: the one out of place moves."""
    moved = []
    for i in range(1, len(notes)):
        a, b = notes[i - 1], notes[i]
        if not is_slide(b) or b["start"] - a["end"] > NEAR or not leaps(a, b) or voice and voice.travels(a, b):
            continue
        up, down = (b, a) if b["midi"] > a["midi"] else (a, b)
        wrong, same = None, False
        if voice:
            p, q = voice.pitch(a), voice.pitch(b)
            same = p is not None and q is not None and abs(p - q) <= OFF       # one long note for the voice: one of them is wrong
            proof, own = _proof([up], voice, doubt), voice.odd_db(down, down["midi"])
            if proof >= 0 and (same or doubt and doubt(up) > 0):
                wrong = up
            elif doubt and doubt(up) < 0 and (own is not None and own <= NOT_THERE or same and proof <= -SURE):
                wrong = down
        if wrong is None and (same or not voice):  # nothing that tells: the notes around, then the longer one
            far = [abs(x["midi"] - y["midi"]) if 0 <= k < len(notes) - 1 and y["start"] - x["end"] <= NEAR else 0
                   for k, x, y in ((i - 2, notes[max(0, i - 2)], a), (i, b, notes[min(i + 1, len(notes) - 1)]))]
            wrong = a if far[0] > far[1] else b if far[1] > far[0] else min(a, b, key=lambda z: z["end"] - z["start"])
        if wrong is None:
            continue
        to = wrong["midi"] + (-12 if wrong is up else 12)
        if low <= to <= high:
            wrong["midi"] = to
            moved.append(wrong)
    return moved


def settle(notes: list[dict], voice: Voice | None, doubt=None, low: int = 36, high: int = 84) -> list[dict]:
    """
    Puts in the octave of the voice, in place, half a syllable, a syllable or a run of them. low, high: the pitches a
    note may end at. Returns the notes that moved.
    """
    before = {id(x): x["midi"] for x in notes}
    for _ in range(3):                 # what moves tells about the notes next to it
        if not _pass(notes, voice, doubt, low, high):
            break
    return [x for x in notes if x["midi"] != before[id(x)]]


def _pass(notes: list[dict], voice: Voice | None, doubt, low: int, high: int) -> list[dict]:
    notes.sort(key=lambda x: x["start"])
    up = [voice.octaves(x) for x in notes] if voice else []
    known = [k for k in up if k is not None]
    usual = Counter(known).most_common(1)[0][0] if known else 0
    moved = _inside(notes, voice, doubt, low, high)
    if not known:
        return moved
    up = [voice.octaves(x) for x in notes]
    i = 0
    while i < len(notes):
        if up[i] is None or up[i] <= usual:
            i += 1
            continue
        j = i
        while j + 1 < len(notes) and notes[j + 1]["start"] - notes[j]["end"] < NEAR and (
                up[j + 1] == up[i] or up[j + 1] is None and abs(notes[j + 1]["midi"] - notes[j]["midi"]) <= STEP):
            j += 1
        while up[j] is None:
            j -= 1
        run = notes[i:j + 1]
        # how much closer the notes at both sides get
        near = [abs(e["midi"] - o["midi"]) - abs(e["midi"] - 12 - o["midi"])
                for e, o in ((run[0], notes[i - 1] if i else None), (run[-1], notes[j + 1] if j + 1 < len(notes) else None))
                if o is not None and max(o["start"], e["start"]) - min(o["end"], e["end"]) < NEAR]
        if near and sum(near) >= 0 and max(near) > 0 and min(x["midi"] for x in run) - 12 >= low \
                and _proof(run, voice, doubt) >= (EVIDENCE if min(near) > 0 else SURE):
            for x in run:
                x["midi"] -= 12
            moved += run
        i = j + 1
    return moved


def tidy(notes: list[dict], moved: list[dict]) -> int:
    """A «+» that ends stuck to its own pitch because one of the two moved is the same note: one longer note, in
    place. The others stay: they are where the voice starts again, and joining them loses 0.8 points of onsets F1."""
    ids, out = {id(x) for x in moved}, []
    for x in notes:
        p = out[-1] if out else None
        if p and is_slide(x) and p["midi"] == x["midi"] and x["start"] - p["end"] < GLUED and ids & {id(p), id(x)}:
            p["end"] = max(p["end"], x["end"])
            ids.add(id(p))
        else:
            out.append(x)
    n = len(notes) - len(out)
    notes[:] = out
    return n


def _voice(f0: Path, wav: Path) -> Voice | None:
    try:
        return Voice(json.loads(Path(f0).read_text(encoding="utf-8")), Path(wav))
    except (OSError, ValueError, KeyError):
        return None


def _doubt(work: Path):
    """What each model of the ensemble believed (vocalai.charter_refine leaves it in the work folder)."""
    import vocal_charter as vc
    try:
        with np.load(work / "charter_probs.npz") as z:
            return doubt_of(z["E"].astype(np.float32), vc.FRAME_S, vc.LO)
    except (OSError, ValueError, KeyError):
        return None


def review(data: dict, work: Path, f0: Path, wav: Path, rng: tuple[int, int] | None = None) -> int:
    """
    Every voice of data, in place, whatever wrote it; run it on the final notes, before slides.apply. Doing it twice
    changes nothing. f0, wav: the voice the melody was heard on; rng: the range the user gave for the singer.
    Returns how many notes changed octave.
    """
    work = Path(work)
    low, high = rng or (36, 84)
    heard = "charter" in data.get("stats", {})
    todo = [(data.get("notes", []), _voice(f0, wav), _doubt(work) if heard else None, low, high)]
    todo += [(h.get("notes", []), None, None, 36, 84) for h in data.get("harmonies", [])]       # their own pitch is not known
    for v in data.get("duet", []):
        g, folder = ("male", "duet_man") if v.get("who") == "man" else ("female", "duet_woman")
        todo.append((v.get("notes", []), _voice(work / f"f0_{g}.json", work / f"{g}.wav"), _doubt(work / folder) if heard else None, 36, 84))
    moved = joined = 0
    for notes, voice, doubt, a, b in todo:
        m = settle(notes, voice, doubt, a, b)
        moved += len(m)
        joined += tidy(notes, m)
    stats = data.setdefault("stats", {})
    stats["octaves"], stats["joined"] = stats.get("octaves", 0) + moved, stats.get("joined", 0) + joined
    if "notes" in stats:
        stats["notes"] = len(data["notes"])
    for h in data.get("harmonies", []):
        if joined and "notes" in h.get("stats", {}):
            h["stats"]["notes"] = len(h["notes"])
    return moved
