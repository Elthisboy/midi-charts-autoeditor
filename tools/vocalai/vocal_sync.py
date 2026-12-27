"""
Do these notes sit on this voice? Slides written notes (a karaoke's) over what the own vocal model hears in
the vocal stem and keeps the offset where their pitches and their starts agree best with it.

Measured on 28 official charts moved up to 1.8 s on purpose: median error 7 ms, worst 30 ms. Against the
voice of another song the margin never passes 0.02; on the right one it is never under 0.27.
"""
from __future__ import annotations

import numpy as np

import vocal_charter as vc

STEP_MS = 20.0
SEARCH_MS = 30_000.0        # another rip of the song can start that much earlier or later
MIN_MARGIN = 0.12           # how far the best offset must beat any other one to believe it
WINDOW_MS = 30_000.0        # stretches checked on their own: another version of the song drifts away
WINDOW_SEARCH_MS = 1500.0
WINDOW_NOTES = 15
OFF_MS = 150.0              # a stretch further than this from the song's offset is out of sync


def prepare(P: np.ndarray, O: np.ndarray):
    """Running sums of each pitch class, and the onsets heard (vocal_charter.predict_ensemble's P, O)."""
    sung = P[:, 1:vc.TALKY]
    chroma = np.zeros((len(P), 12))
    for i in range(sung.shape[1]):
        chroma[:, (i + vc.LO) % 12] += sung[:, i]          # a karaoke may be written an octave off
    return np.vstack([np.zeros(12), np.cumsum(chroma, axis=0)]), O[:, 0]


def best_offset(heard, notes: list, centre: float = 0.0, search: float = SEARCH_MS) -> tuple[float, float]:
    """(ms to add to the notes, margin over any offset 0.4 s or more away). notes: [(start ms, end ms, midi)]."""
    acc, on = heard
    n = len(on)
    frame = vc.FRAME_S * 1000
    arr = np.array([(a, max(b, a + frame), p) for a, b, p in notes], float)
    offs = centre + np.arange(-search, search + STEP_MS, STEP_MS)
    pc = arr[:, 2].astype(int) % 12
    a = np.clip(np.rint((arr[:, 0][None] + offs[:, None]) / frame).astype(int), 0, n)
    b = np.clip(np.rint((arr[:, 1][None] + offs[:, None]) / frame).astype(int), 0, n)
    pitch = (acc[b, pc] - acc[a, pc]).sum(axis=1) / max(1.0, (arr[:, 1] - arr[:, 0]).sum() / frame)
    inside = (a > 0) & (a < n)
    hit = np.max([on[np.clip(a + k, 0, n - 1)] * w for k, w in ((-1, 0.7), (0, 1.0), (1, 0.7))], axis=0) * inside
    score = pitch + hit.mean(axis=1)
    i = int(score.argmax())
    d = 0.0
    if 0 < i < len(score) - 1:
        bend = score[i - 1] - 2 * score[i] + score[i + 1]
        d = 0.5 * (score[i - 1] - score[i + 1]) / bend if bend < 0 else 0.0
    far = np.abs(offs - offs[i]) >= 400
    return float(offs[i] + d * STEP_MS), float(score[i] - score[far].max()) if far.any() else 0.0


def measure(P: np.ndarray, O: np.ndarray, notes: list) -> dict:
    """offset_ms, margin, sure, and the stretches that ask for another offset: [{ms, offset_ms}]."""
    notes = sorted((float(a), float(b), int(p)) for a, b, p in notes)
    if len(notes) < WINDOW_NOTES or len(P) < 50:
        return {"offset_ms": 0.0, "margin": 0.0, "sure": False, "windows": 0, "off": []}
    heard = prepare(P, O)
    offset, margin = best_offset(heard, notes)
    sure = margin >= MIN_MARGIN
    off, windows = [], 0
    if sure:
        for s in np.arange(notes[0][0], notes[-1][1], WINDOW_MS):
            part = [x for x in notes if s <= x[0] < s + WINDOW_MS]
            if len(part) < WINDOW_NOTES:
                continue
            o, m = best_offset(heard, part, offset, WINDOW_SEARCH_MS)
            if m < MIN_MARGIN:
                continue
            windows += 1
            if abs(o - offset) > OFF_MS:
                off.append({"ms": round(float(part[0][0] + o)), "offset_ms": round(o)})
    return {"offset_ms": round(offset, 1), "margin": round(margin, 3), "sure": sure, "windows": windows, "off": off}


def run(vocals, notes: list, device: str) -> dict:
    nets = vc.load(device)[0]
    P, O = vc.predict_ensemble(vc.features(vc.load16(vocals), vc.load_rmvpe(device)), nets, device)
    return measure(P, O, notes)
