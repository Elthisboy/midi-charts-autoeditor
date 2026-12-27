"""
Hard / Medium / Easy learned from official charts, for the generated charts — the same model and the
same input as the editor's LearnedReducer.cs (both must stay in step with tools/train/reducer.py
features()). It only decides which Expert onsets stay and the chord each one becomes; the caller keeps
its own tails and HOPOs.

The model (models/reducer.onnx + reducer.json next to this file) runs on the CPU with onnxruntime; when
it is missing or anything fails, decide() returns None and the generator uses its rules.
"""
from __future__ import annotations

import bisect
import json
import math
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
MODEL = HERE / "models" / "reducer.onnx"
META = HERE / "models" / "reducer.json"

NL, NSHAPE = 6, 64
NF = NL + 3 + 13 + 16
PERIODS = (0.5, 1, 2, 4, 8, 16, 32, 64)
PARTS = ("guitar", "bass", "drums", "keys")
LOWER = ("hard", "medium", "easy")
MIN_ONSETS = 16

_session = None
_meta = None
_error: str | None = None


def _load():
    global _session, _meta, _error
    if _session is not None or _error is not None:
        return _session
    try:
        import onnxruntime as ort
        _meta = json.loads(META.read_text(encoding="utf-8"))
        if int(_meta["features"]) != NF:
            raise ValueError("versión de modelo distinta")
        opts = ort.SessionOptions()
        opts.inter_op_num_threads = 1
        _session = ort.InferenceSession(str(MODEL), opts, providers=["CPUExecutionProvider"])
    except Exception as e:                                   # noqa: BLE001 — no model: the rules
        _error = f"{type(e).__name__}: {e}"
    return _session


def error() -> str | None:
    _load()
    return _error


# ── what each difficulty allows (DifficultyReducer.Squeeze / LegalChord) ──

def _legal_chord(lanes, d):
    lanes = sorted(set(lanes))
    if not lanes:
        return []
    if d == "easy" or len(lanes) == 1:
        return [lanes[0]]
    if len(lanes) >= 3:
        if d != "expert":
            lanes = [lanes[0], lanes[-1]]
        elif 0 in lanes and 4 in lanes:
            lanes.remove(4)
    if len(lanes) == 2:
        pair = (lanes[0], lanes[1])
        if d == "hard" and pair == (0, 4):
            return [0, 3]
        if d == "medium" and pair in ((0, 3), (0, 4), (1, 4)):
            return [lanes[0]]
    return lanes


def _squeeze(part, lanes, d):
    n = 5 if part in ("keys", "drums") else {"medium": 4, "easy": 3}.get(d, 5)
    ls = sorted({(3 if l == 4 else l) if n == 4 else (2 if l >= 3 else l) if n == 3 else l for l in lanes})
    mx = ({"bass": 2, "keys": 4}.get(part, 3) if d == "expert" else (3 if part == "keys" else 2) if d == "hard"
          else 2 if d == "medium" else 1)
    if len(ls) > mx:
        ls = ls[len(ls) - mx:] if part == "keys" else ls[:mx]
    return _legal_chord(ls, d)


_LEGAL: dict = {}


def _legal(part, d) -> np.ndarray:
    if (part, d) not in _LEGAL:
        ok = np.zeros(NSHAPE, bool)
        for m in range(1, NSHAPE):
            lanes = [l for l in range(NL) if m >> l & 1]
            if 5 in lanes:
                continue
            ok[m] = (len([l for l in lanes if l != 0]) <= 2) if part == "drums" else _squeeze(part, lanes, d) == lanes
        _LEGAL[(part, d)] = ok
    return _LEGAL[(part, d)]


# ── features ──────────────────────────────────────────────────────────────

def _snap(q: float) -> float:
    r = round(q * 960) / 960
    return r if abs(q - r) < 1e-4 else q


def _bar_start(sigs: list[tuple[float, float]], q: float) -> float:
    """sigs: [(quarter position, quarters per bar)] sorted (chartai.load_signatures)."""
    i = max(0, bisect.bisect_right([s for s, _ in sigs], q + 1e-6) - 1)
    s, qpb = sigs[i] if sigs else (0.0, 4.0)
    return s + math.floor((q - s) / qpb + 1e-6) * qpb


def features(onsets: list[dict], beat_of, ms_of, sigs) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """onsets: [{t, end (ms), lanes (sorted), hopo, strum, toms}] in time order (hopo / strum = forced by a marker)."""
    n = len(onsets)
    beats = np.array([_snap(beat_of(o["t"])) for o in onsets])
    x = np.zeros((n, NF), np.float32)
    frac = np.zeros(n, np.int64)
    bib = np.zeros(n, np.int64)
    hopo_gap = 170 / 480
    sigs = sorted(sigs) or [(0.0, 4.0)]
    for i, o in enumerate(onsets):
        b = beats[i]
        for l in o["lanes"]:
            x[i, l] = 1
        for l in o.get("toms", ()):
            if 2 <= l <= 4:
                x[i, NL + l - 2] = 1
        gp = b - beats[i - 1] if i > 0 else 8
        gn = beats[i + 1] - b if i + 1 < n else 8
        sus = _snap(beat_of(o["end"])) - b
        single = len(o["lanes"]) == 1
        auto = single and i > 0 and gp <= hopo_gap + 1e-6 and o["lanes"][0] not in onsets[i - 1]["lanes"]
        dens = int(np.sum((beats >= b - 2 - 1e-6) & (beats < b + 2 - 1e-6)))
        mpb = (ms_of(b + 1e-3) - ms_of(b)) * 1000.0
        f = NL + 3
        x[i, f + 0] = len(o["lanes"]) / 3
        x[i, f + 1] = math.log2(max(gp, 1 / 64)) / 4
        x[i, f + 2] = math.log2(max(gn, 1 / 64)) / 4
        x[i, f + 3] = math.log2(sus) / 3 if sus > 1 / 3 else -1.5
        x[i, f + 4] = bool(o.get("hopo"))
        x[i, f + 5] = bool(o.get("strum"))
        x[i, f + 7] = bool(auto)
        x[i, f + 11] = mpb / 1000.0
        x[i, f + 12] = dens / 16
        p = NL + 3 + 13
        for k, per in enumerate(PERIODS):
            x[i, p + 2 * k] = math.sin(2 * math.pi * b / per)
            x[i, p + 2 * k + 1] = math.cos(2 * math.pi * b / per)
        frac[i] = int(np.round((b - math.floor(b)) * 48)) % 48
        bib[i] = int(min(7, max(0, math.floor(b - _bar_start(sigs, b) + 1e-6))))
    return x, frac, bib


def decide(part: str, onsets: list[dict], beat_of, ms_of, sigs, diffs=LOWER) -> dict[str, list] | None:
    """{diff: [chord lanes or None (dropped)] per Expert onset}, or None (no model / not usable)."""
    if part not in PARTS or len(onsets) < MIN_ONSETS or any(l < 0 or l > 4 for o in onsets for l in o["lanes"]):
        return None
    sess = _load()
    if sess is None:
        return None
    try:
        x, frac, bib = features(onsets, beat_of, ms_of, sigs)
        n = len(onsets)
        win, ctx = int(_meta["window"]), int(_meta["context"])
        step = win - 2 * ctx
        keep = np.zeros((n, 3), np.float32)
        shape = np.zeros((n, 3, NSHAPE), np.float32)
        for s in range(0, n, step):
            a = max(0, s - ctx)
            b = min(n, a + win)
            k, sh = sess.run(["keep", "shape"], {"x": x[None, a:b], "frac": frac[None, a:b], "bib": bib[None, a:b],
                                                 "part": np.array([PARTS.index(part)], np.int64)})
            lo, hi = s - a, min(s + step, n) - a
            keep[a + lo:a + hi] = 1 / (1 + np.exp(-k[0, lo:hi]))
            shape[a + lo:a + hi] = sh[0, lo:hi]
        out = {}
        for d in diffs:
            k = LOWER.index(d)
            thr = float(_meta["thresholds"].get(f"{part}/{d}", 0.5))
            legal = _legal(part, d)
            chords = []
            for i in range(n):
                if keep[i, k] < thr:
                    chords.append(None)
                    continue
                m = int(np.where(legal, shape[i, k], -np.inf).argmax())
                chords.append([l for l in range(NL) if m >> l & 1])
            out[d] = chords
        return out
    except Exception as e:                                   # noqa: BLE001
        global _error
        _error = f"{type(e).__name__}: {e}"
        return None
