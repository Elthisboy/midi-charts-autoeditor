"""
Bass and drums from two listeners: Fretformer 3 (hears the whole song, better colours) and our charter model
(better rhythm figures on the chart's grid). Every grid position starts with the charter's own probability of a
note; an onset of Fretformer there raises it and its silence lowers it. Colours come from Fretformer where it
plays and from the charter where it does not.

Only as good as the grid: when Fretformer's onsets do not sit on the chart's grid (a tempo map that is not the
song's), `on_grid` says no and the caller keeps Fretformer's notes as they are.

numpy only, no models: chartai.py brings both sides (bench: tools/bench/rhythm_val.py).
"""
from __future__ import annotations

import numpy as np

TOL_MS = 45.0                       # an onset belongs to a grid position this close
BASS = (3.0, 1.5)                   # what a Fretformer onset adds to the log-odds / what its silence takes
DRUMS = (5.0, 2.0)
OFF_GRID = 0.20                     # median distance to 16ths or triplets, in their steps (a wrong tempo map: 0.21 and up)
DRIFT_MS = 8000.0                   # Fretformer hears late or early by the same amount for this long around an onset
NEAR_MS = 2000.0                    # a hand only our model hears takes the colour played around it
LANES = np.array([[shape >> lane & 1 for lane in range(5)] for shape in range(32)], np.float64)


def _logit(p):
    p = np.clip(p, 1e-4, 1 - 1e-4)
    return np.log(p / (1 - p))


def onsets(rows: list[dict]) -> list[tuple[float, list[dict]]]:
    out: list[tuple[float, list[dict]]] = []
    for r in sorted(rows, key=lambda r: (r["t"], r["lane"])):
        if out and r["t"] - out[-1][0] <= 10:
            out[-1][1].append(r)
        else:
            out.append((float(r["t"]), [r]))
    return out


def on_grid(rows: list[dict], ms: np.ndarray) -> bool:
    """The song really follows this grid: its onsets fall on it far better than by chance."""
    ts = np.array([t for t, _ in onsets(rows)])
    if len(ts) < 20 or len(ms) < 12:
        return False
    best = 1.0
    for step in (3, 4):                                          # twelfths of a beat: 16ths, triplet 8ths
        g = ms[::step]
        i = np.clip(np.searchsorted(g, ts), 1, len(g) - 1)
        off = np.minimum(abs(g[i] - ts), abs(g[i - 1] - ts)) / np.maximum(g[i] - g[i - 1], 1e-6)
        best = min(best, float(np.median(off)))
    return best <= OFF_GRID


def _drift(ms, ts: np.ndarray, logit) -> np.ndarray:
    """How late Fretformer is around each onset, against the positions our model is sure of (0 with too few)."""
    sure = ms[logit > 0]
    if len(sure) < 2 or not len(ts):
        return np.zeros(len(ts))
    i = np.clip(np.searchsorted(sure, ts), 1, len(sure) - 1)
    off = np.where(abs(sure[i] - ts) < abs(sure[i - 1] - ts), ts - sure[i], ts - sure[i - 1])
    ok = abs(off) <= TOL_MS
    t, off = ts[ok], off[ok]
    a, b = np.searchsorted(t, ts - DRIFT_MS), np.searchsorted(t, ts + DRIFT_MS)
    return np.array([np.median(off[x:y]) if y - x >= 8 else 0.0 for x, y in zip(a, b)])


def _place(ms, found, logit) -> dict[int, list[dict]]:
    """Fretformer's onsets by grid position: of the positions within reach, the likeliest near one."""
    at: dict[int, list[dict]] = {}
    drift = _drift(ms, np.array([t for t, _ in found]), logit)
    for (t, rows), late in zip(found, drift):
        t -= late
        a, b = np.searchsorted(ms, [t - TOL_MS, t + TOL_MS])
        if a < b:
            at.setdefault(int(a + np.argmax(logit[a:b] - abs(ms[a:b] - t) / 12)), []).extend(rows)
    return at


def _peaks(score, thr: float) -> list[int]:
    """Positions over the threshold, never two in a row (1/48 apart is one hit heard twice)."""
    ok = score >= _logit(np.array(thr))
    out = []
    for i in np.nonzero(ok)[0]:
        prev = i > 0 and ok[i - 1] and score[i - 1] >= score[i]
        nxt = i + 1 < len(ok) and ok[i + 1] and score[i + 1] > score[i]
        if not prev and not nxt:
            out.append(int(i))
    return out


def _evidence(n: int, at, weights, wanted=None):
    e = np.full(n, -weights[1])
    for i, rows in at.items():
        if wanted is None or any(r["lane"] in wanted for r in rows):
            e[i] = weights[0]
    return e


def bass(ms: np.ndarray, P: np.ndarray, own_rows: list[dict], rows: list[dict], thr: float) -> list[dict]:
    """Expert rows {t, len, lane, hopo, tap, strum, force}. P: charter probability per shape (0 = no note);
    own_rows: what the charter would write alone (its sustains, for the notes only it hears)."""
    note = _logit(1 - P[:, 0])
    at = _place(ms, onsets(rows), note)
    keep = _peaks(note + _evidence(len(ms), at, BASS), thr)
    own_len = {round(float(r["t"]), 1): float(r.get("len", 0.0)) for r in own_rows}
    out = []
    for j, i in enumerate(keep):
        t = round(float(ms[i]), 1)
        gap = float(ms[keep[j + 1]] - ms[i]) if j + 1 < len(keep) else 1e9
        if i in at:
            src = {int(r["lane"]): r for r in at[i]}
            length = max(float(r.get("len", 0.0)) for r in at[i])
        else:
            shape = int(P[i, 1:].argmax()) + 1
            src = {lane: {} for lane in range(5) if shape >> lane & 1}
            length = own_len.get(t, 0.0)
        length = max(0.0, min(length, gap - 20.0))
        for lane in sorted(src):
            r = src[lane]
            out.append({"t": t, "len": round(length, 1), "lane": lane, "hopo": bool(r.get("hopo")), "tap": bool(r.get("tap")),
                        "strum": bool(r.get("strum")), "force": bool(r.get("force"))})
    return out


def drums(ms: np.ndarray, P: np.ndarray, A: np.ndarray, rows: list[dict], thr: float) -> list[dict]:
    """Expert rows {t, len, lane, vel, tom}: kick, snare and hands decided apart, then joined into hits. A:
    the charter's extras (column lane − 1 = tom). Never more than two hands at once."""
    lane_p = P @ LANES
    hands_p = (P * (LANES[:, 2:].sum(1) > 0)).sum(1)
    note = _logit(1 - P[:, 0])
    at = _place(ms, onsets(rows), note)
    played = [(ms[i], max((r for r in at[i] if r["lane"] >= 2), key=lambda r: r["lane"]))
              for i in sorted(at) if any(r["lane"] >= 2 for r in at[i])]
    played_t = np.array([t for t, _ in played])

    def colour(i: int) -> tuple[int, bool]:
        own = 2 + int(lane_p[i, 2:].argmax())
        if A[i, own - 1] >= 0.5:
            return own, True                                     # a tom of a fill: ours
        k = int(np.searchsorted(played_t, ms[i]))
        near = [r["lane"] for t, r in played[max(0, k - 4):k + 4] if abs(t - ms[i]) < NEAR_MS and not r.get("tom")]
        return (max(sorted(set(near)), key=near.count) if near else own), False

    hits: dict[int, dict[int, bool]] = {}
    for p, wanted in ((lane_p[:, 0], {0}), (lane_p[:, 1], {1}), (hands_p, {2, 3, 4})):
        for i in _peaks(_logit(p) + _evidence(len(ms), at, DRUMS, wanted), thr):
            heard = {int(r["lane"]): bool(r.get("tom")) for r in at.get(i, []) if r["lane"] in wanted}
            if not heard:
                heard = dict([colour(i)]) if 2 in wanted else {min(wanted): False}
            hits.setdefault(i, {}).update(heard)
    strength = {i: note[i] + (DRUMS[0] if i in at else 0.0) for i in hits}
    for i in sorted(hits):                                       # kick here and hands 1/48 later: one hit
        if i in hits and i + 1 in hits:
            keep, drop = (i, i + 1) if strength[i] >= strength[i + 1] else (i + 1, i)
            hits[keep] = {**hits.pop(drop), **hits[keep]}
    out = []
    for i in sorted(hits):
        hands = sorted((lane for lane in hits[i] if lane), key=lambda lane: -lane_p[i, lane])[:2]
        for lane in sorted(([0] if 0 in hits[i] else []) + hands):
            out.append({"t": round(float(ms[i]), 1), "len": 0.0, "lane": lane, "vel": 100, "tom": bool(lane >= 2 and hits[i][lane])})
    return out
