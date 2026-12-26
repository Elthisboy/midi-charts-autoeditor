"""
Step 1 — Hard / Medium / Easy learned from the official charts (no audio: Expert in, the lower
difficulties out).

    python reducer.py data               # onset sequences of every part → _work/reducer/data.pkl
    python reducer.py train [--epochs N] # trains → _work/reducer/model.pt
    python reducer.py eval  [--split test]  # model vs the editor's rules (DifficultyReducer.cs) per part

The model reads the Expert chart onset by onset (colours, where it sits in the beat and the bar, gaps,
sustain, HOPO, tempo…) with a small bidirectional transformer, and for each lower difficulty says
whether the onset stays, which colours it keeps and whether it keeps its tail. The difficulty rules
Rock Band enforces (lanes per difficulty, chord size, allowed shapes) are applied after it, like the
editor does.
"""
from __future__ import annotations

import json
import math
import pickle
import sys
import time
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from library import (F_2X, F_HOPO, F_SOLO, F_SP, F_STRUM, F_TAP, F_TOM, WORK, TempoMap, bar_starts)

OUT = WORK / "reducer"
PARTS = ("guitar", "bass", "drums", "keys")
LOWER = ("hard", "medium", "easy")
NL = 6                                   # lanes: 0-4 colours, 5 = open


# ── onsets ────────────────────────────────────────────────────────────────

@dataclass
class Onset:
    tick: int
    lanes: tuple[int, ...]               # 0-4, 5 = open
    end: int                             # longest tail (tick)
    flags: int                           # OR of the notes' flags
    tom: tuple[int, ...] = ()            # drum lanes that are toms


def onsets(notes: np.ndarray, tmap: TempoMap, chord_ms: float = 10.0) -> list[Onset]:
    """Notes that start within chord_ms of each other are one onset (like DifficultyReducer.Group)."""
    out: list[Onset] = []
    if len(notes) == 0:
        return out
    ms = tmap.ms(notes["start"])
    first_ms = None
    for n, m in zip(notes, ms):
        lane = 5 if n["lane"] == 7 else int(n["lane"])
        if out and m - first_ms <= chord_ms:
            o = out[-1]
            if lane not in o.lanes:
                o.lanes = tuple(sorted(o.lanes + (lane,)))
            o.end = max(o.end, int(n["end"]))
            o.flags |= int(n["flags"])
            if n["flags"] & F_TOM and lane not in o.tom:
                o.tom = o.tom + (lane,)
            continue
        first_ms = m
        out.append(Onset(int(n["start"]), (lane,), int(n["end"]), int(n["flags"]),
                         (lane,) if n["flags"] & F_TOM else ()))
    return out


def match(a: list[Onset], b: list[Onset], tol: int) -> dict[int, int]:
    """Index in a → index in b of onsets at the same tick (± tol)."""
    tb = np.array([o.tick for o in b]) if b else np.zeros(0, int)
    out = {}
    for i, o in enumerate(a):
        if len(tb) == 0:
            break
        j = int(np.searchsorted(tb, o.tick))
        best = None
        for k in (j - 1, j):
            if 0 <= k < len(tb) and abs(tb[k] - o.tick) <= tol and (best is None or abs(tb[k] - o.tick) < abs(tb[best] - o.tick)):
                best = k
        if best is not None:
            out[i] = best
    return out


# ── features ──────────────────────────────────────────────────────────────

PERIODS = (0.5, 1, 2, 4, 8, 16, 32, 64)
NF = NL + 3 + 13 + 2 * len(PERIODS)


def features(ons: list[Onset], song: dict, tmap: TempoMap) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """float features (n, NF), position in the beat (n,) in 48ths, beat in the bar (n,)."""
    tpb = song["tpb"]
    n = len(ons)
    ticks = np.array([o.tick for o in ons], dtype=np.float64)
    beats = ticks / tpb
    bars = bar_starts(song, int(ticks[-1]) + 1)
    bar_i = np.clip(np.searchsorted(bars, ticks, side="right") - 1, 0, len(bars) - 1)
    beat_in_bar = np.clip(np.floor((ticks - bars[bar_i]) / tpb + 1e-6), 0, 7).astype(np.int64)
    frac48 = (np.round((ticks % tpb) / tpb * 48).astype(np.int64)) % 48
    gap_prev = np.diff(beats, prepend=beats[0] - 8)
    gap_next = np.diff(beats, append=beats[-1] + 8)
    mpb = tmap.ms_per_beat(ticks)
    hopo_gap = tpb * 170 / 480
    dens = np.searchsorted(beats, beats + 2) - np.searchsorted(beats, beats - 2)
    x = np.zeros((n, NF), dtype=np.float32)
    prev = None
    for i, o in enumerate(ons):
        for l in o.lanes:
            x[i, l] = 1
        for l in o.tom:
            if 2 <= l <= 4:
                x[i, NL + l - 2] = 1
        single = len(o.lanes) == 1
        auto = single and prev is not None and o.tick - prev.tick <= hopo_gap and o.lanes[0] not in prev.lanes
        f = NL + 3
        sus = (o.end - o.tick) / tpb
        x[i, f:f + 13] = [
            len(o.lanes) / 3, math.log2(max(gap_prev[i], 1 / 64)) / 4, math.log2(max(gap_next[i], 1 / 64)) / 4,
            math.log2(sus) / 3 if sus > 1 / 3 else -1.5, bool(o.flags & F_HOPO), bool(o.flags & F_STRUM),
            bool(o.flags & F_TAP), bool(auto), bool(o.flags & F_2X), bool(o.flags & F_SP), bool(o.flags & F_SOLO),
            mpb[i] / 1000.0, dens[i] / 16,
        ]
        prev = o
    f = NL + 3 + 13
    for k, p in enumerate(PERIODS):
        x[:, f + 2 * k] = np.sin(2 * np.pi * beats / p)
        x[:, f + 2 * k + 1] = np.cos(2 * np.pi * beats / p)
    return x, frac48, beat_in_bar


def lanes_vec(lanes) -> np.ndarray:
    v = np.zeros(NL, dtype=np.float32)
    for l in lanes:
        v[l] = 1
    return v


EDITOR_FLAGS = F_HOPO | F_TOM


def as_editor_sees(notes: np.ndarray) -> np.ndarray:
    """What the editor (and the generator) has of a chart: no 2× kick or open notes (it does not load
    them) and only the forced-HOPO and tom flags (no forced strum, tap, star power or solo)."""
    keep = (notes["lane"] <= 4) & ((notes["flags"] & F_2X) == 0)
    out = notes[keep].copy()
    out["flags"] &= EDITOR_FLAGS
    return out


def build_example(song: dict, part: str) -> dict | None:
    gems = song["parts"].get(part, {})
    if "expert" not in gems or not all(d in gems for d in LOWER):
        return None
    gems = {d: as_editor_sees(a) for d, a in gems.items()}
    tmap = TempoMap(song["tpb"], song["tempos"])
    ex = onsets(gems["expert"], tmap)
    if len(ex) < 50:
        return None
    tpb = song["tpb"]
    tol = max(1, tpb // 48)
    x, frac, bib = features(ex, song, tmap)
    n = len(ex)
    keep = np.zeros((n, 3), np.float32)
    lanes = np.zeros((n, 3, NL), np.float32)
    sus = np.zeros((n, 3), np.float32)
    mask = np.ones(3, np.float32)
    missed = []
    ex_set = {(o.tick, o.lanes) for o in ex}
    for k, d in enumerate(LOWER):
        lo = onsets(gems[d], tmap)
        # Medium / Easy identical to Expert = never reduced (left as a copy); Hard can honestly be the
        # whole Expert of a simple part (official bass often is), so it stays
        if k > 0 and {(o.tick, o.lanes) for o in lo} == ex_set:
            mask[k] = 0
            missed.append(0)
            continue
        m = match(ex, lo, tol)
        missed.append(len(lo) - len(m))
        for i, j in m.items():
            keep[i, k] = 1
            lanes[i, k] = lanes_vec(lo[j].lanes)
            sus[i, k] = (lo[j].end - lo[j].tick) > tpb / 3
    return {"id": song["id"], "part": part, "tpb": tpb, "x": x, "frac": frac, "bib": bib, "keep": keep, "lanes": lanes,
            "sus": sus, "mask": mask, "missed": missed, "n_lower": [len(gems[d]) for d in LOWER]}


def cmd_data():
    from concurrent.futures import ProcessPoolExecutor
    man = json.loads((WORK / "manifest.json").read_text(encoding="utf-8"))
    rows = [r for r in man if "error" not in r]
    OUT.mkdir(parents=True, exist_ok=True)
    t0 = time.time()
    data = {"train": [], "val": [], "test": []}
    with ProcessPoolExecutor(max_workers=10) as ex:
        for r, exs in zip(rows, ex.map(_examples, [r["id"] for r in rows], chunksize=16)):
            data[r["split"]].extend(exs)
    (OUT / "data.pkl").write_bytes(pickle.dumps(data, protocol=pickle.HIGHEST_PROTOCOL))
    for s, v in data.items():
        per = {p: sum(e["part"] == p for e in v) for p in PARTS}
        onsets_n = sum(len(e["x"]) for e in v)
        print(f"{s:5s} {len(v)} partes ({per}), {onsets_n} ataques Expert")
    tr = data["train"]
    for p in PARTS:
        es = [e for e in tr if e["part"] == p]
        for k, d in enumerate(LOWER):
            lower = sum(e["n_lower"][k] for e in es if e["mask"][k])
            miss = sum(e["missed"][k] for e in es if e["mask"][k])
            copies = sum(1 for e in es if not e["mask"][k])
            print(f"  {p:6s} {d:6s} notas fuera de Expert {miss / max(1, lower):.1%}, copias de Expert {copies}")
    print(f"{time.time() - t0:.0f} s")


def _examples(sid: str) -> list[dict]:
    song = pickle.loads((WORK / "charts" / f"{sid}.pkl").read_bytes())
    out = []
    for p in PARTS:
        try:
            e = build_example(song, p)
        except Exception as err:                       # noqa: BLE001
            print("  error", sid, p, err)
            e = None
        if e:
            out.append(e)
    return out


# ── model ─────────────────────────────────────────────────────────────────

def make_model(d: int = 192, layers: int = 6, heads: int = 6):
    import torch
    import torch.nn as nn

    class Reducer(nn.Module):
        def __init__(self):
            super().__init__()
            self.inp = nn.Linear(NF, d)
            self.frac = nn.Embedding(48, d)
            self.bib = nn.Embedding(8, d)
            self.part = nn.Embedding(len(PARTS), d)
            layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=0.15, batch_first=True, norm_first=True)
            self.enc = nn.TransformerEncoder(layer, layers)
            self.norm = nn.LayerNorm(d)
            self.head = nn.Linear(d, 3 * (1 + NSHAPE))

        def forward(self, x, frac, bib, part, pad):
            h = self.inp(x) + self.frac(frac) + self.bib(bib) + self.part(part)[:, None, :]
            h = self.norm(self.enc(h, src_key_padding_mask=pad))
            o = self.head(h).view(*h.shape[:2], 3, 1 + NSHAPE)
            return o[..., 0], o[..., 1:]                                  # keep logit, chord-shape logits

    return Reducer()


WIN = 512


def batches(data: list[dict], bs: int, rng: np.random.Generator, train: bool):
    """Windows of WIN onsets (random offsets when training)."""
    import torch
    items = []
    for e in data:
        n = len(e["x"])
        if train:
            for _ in range(max(1, n // (WIN // 2))):
                s = int(rng.integers(0, max(1, n - WIN + 1)))
                items.append((e, s))
        else:
            for s in range(0, n, WIN):
                items.append((e, s))
    if train:
        rng.shuffle(items)
    for b in range(0, len(items), bs):
        chunk = items[b:b + bs]
        L = max(min(WIN, len(e["x"]) - s) for e, s in chunk)
        B = len(chunk)
        x = np.zeros((B, L, NF), np.float32)
        frac = np.zeros((B, L), np.int64)
        bib = np.zeros((B, L), np.int64)
        part = np.zeros(B, np.int64)
        pad = np.ones((B, L), bool)
        keep = np.zeros((B, L, 3), np.float32)
        lanes = np.zeros((B, L, 3, NL), np.float32)
        sus = np.zeros((B, L, 3), np.float32)
        mask = np.zeros((B, 3), np.float32)
        for i, (e, s) in enumerate(chunk):
            n = min(WIN, len(e["x"]) - s)
            x[i, :n] = e["x"][s:s + n]
            frac[i, :n] = e["frac"][s:s + n]
            bib[i, :n] = e["bib"][s:s + n]
            pad[i, :n] = False
            keep[i, :n] = e["keep"][s:s + n]
            lanes[i, :n] = e["lanes"][s:s + n]
            sus[i, :n] = e["sus"][s:s + n]
            mask[i] = e["mask"]
            part[i] = PARTS.index(e["part"])
        t = lambda a: torch.from_numpy(a)
        yield chunk, t(x), t(frac), t(bib), t(part), t(pad), t(keep), t(lanes), t(sus), t(mask)


NSHAPE = 1 << NL                        # a chord = which of the 6 lanes it has (bit mask)
BITS = None


def loss_fn(out, keep, lanes, sus, mask, pad, xs):
    import torch
    import torch.nn.functional as F
    global BITS
    k_logit, s_logit = out
    valid = (~pad)[..., None].float() * mask[:, None, :]                          # (B, L, 3)
    lk = (F.binary_cross_entropy_with_logits(k_logit, keep, reduction="none") * valid).sum() / valid.sum().clamp(min=1)
    kept = valid * keep
    if BITS is None or BITS.device != lanes.device:
        BITS = (2 ** torch.arange(NL, device=lanes.device)).float()
    shape = (lanes * BITS).sum(-1).long()                                          # (B, L, 3)
    ce = F.cross_entropy(s_logit.reshape(-1, NSHAPE), shape.reshape(-1), reduction="none").view_as(kept)
    ll = (ce * kept).sum() / kept.sum().clamp(min=1)
    return lk + 0.5 * ll


def cmd_train(epochs: int = 30):
    import torch
    data = pickle.loads((OUT / "data.pkl").read_bytes())
    dev = "cuda" if torch.cuda.is_available() else "cpu"
    torch.manual_seed(0)
    model = make_model().to(dev)
    print(f"{sum(p.numel() for p in model.parameters()) / 1e6:.1f} M parámetros en {dev}")
    opt = torch.optim.AdamW(model.parameters(), lr=3e-4, weight_decay=0.01)
    rng = np.random.default_rng(0)
    steps = epochs * sum(1 for _ in batches(data["train"], 32, np.random.default_rng(1), True))
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, max_lr=3e-4, total_steps=steps, pct_start=0.05)
    best, bad = 1e9, 0
    t0 = time.time()
    for ep in range(epochs):
        model.train()
        tot, nb = 0.0, 0
        for _, x, frac, bib, part, pad, keep, lanes, sus, mask in batches(data["train"], 32, rng, True):
            x, frac, bib, part, pad = x.to(dev), frac.to(dev), bib.to(dev), part.to(dev), pad.to(dev)
            keep, lanes, sus, mask = keep.to(dev), lanes.to(dev), sus.to(dev), mask.to(dev)
            with torch.autocast(dev, dtype=torch.bfloat16, enabled=dev == "cuda"):
                out = model(x, frac, bib, part, pad)
            loss = loss_fn([o.float() for o in out], keep, lanes, sus, mask, pad, x)
            opt.zero_grad()
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
            opt.step()
            if sched.last_epoch < steps - 1:
                sched.step()
            tot += loss.item()
            nb += 1
        vl = evaluate_loss(model, data["val"], dev)
        print(f"época {ep + 1:2d}  train {tot / nb:.4f}  val {vl:.4f}  {time.time() - t0:.0f} s", flush=True)
        if vl < best - 1e-4:
            best, bad = vl, 0
            torch.save(model.state_dict(), OUT / "model.pt")
        else:
            bad += 1
            if bad >= 5:
                print("sin mejora en 5 épocas: paro")
                break


def evaluate_loss(model, data, dev) -> float:
    import torch
    model.eval()
    tot, nb = 0.0, 0
    with torch.no_grad():
        for _, x, frac, bib, part, pad, keep, lanes, sus, mask in batches(data, 32, None, False):
            x, frac, bib, part, pad = x.to(dev), frac.to(dev), bib.to(dev), part.to(dev), pad.to(dev)
            out = model(x, frac, bib, part, pad)
            tot += loss_fn(out, keep.to(dev), lanes.to(dev), sus.to(dev), mask.to(dev), pad, x).item()
            nb += 1
    return tot / max(1, nb)


# ── the editor's rules (DifficultyReducer.cs), in ticks ──────────────────

GRID_TOL = 0.04


def grid_of(beat: float) -> str:
    f = beat - math.floor(beat)
    if f <= GRID_TOL or f >= 1 - GRID_TOL:
        return "beat"
    if abs(f - 0.5) <= GRID_TOL:
        return "8th"
    if abs(f - 1 / 3) <= GRID_TOL or abs(f - 2 / 3) <= GRID_TOL:
        return "trip"
    return "16th"


def lane_count(part, d):
    return 5 if part in ("keys", "drums") else {"medium": 4, "easy": 3}.get(d, 5)


def chord_max(part, d):
    if d == "expert":
        return {"bass": 2, "keys": 4}.get(part, 3)
    if d == "hard":
        return 3 if part == "keys" else 2
    return 2 if d == "medium" else 1


def legal_chord(lanes, d):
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


def squeeze(part, lanes, d):
    if 5 in lanes:                                        # open notes stay open
        return [5]
    n = lane_count(part, d)
    ls = sorted({(3 if l == 4 else l) if n == 4 else (2 if l >= 3 else l) if n == 3 else l for l in lanes})
    mx = chord_max(part, d)
    if len(ls) > mx:
        ls = ls[len(ls) - mx:] if part == "keys" else ls[:mx]
    return legal_chord(ls, d)


def drum_lanes(lanes, d, grid):
    lanes = sorted(set(lanes))
    kick = 0 in lanes
    pads = [l for l in lanes if l != 0][:2]
    if d == "easy" and kick and pads and grid != "beat":
        kick = False
    return ([0] if kick else []) + pads


def rules_reduce(ons: list[Onset], part: str, d: str, tpb: int) -> list[tuple[int, tuple, bool]]:
    """(tick, lanes, keeps its tail) per kept onset."""
    kept, last = [], -1e9
    beats = [o.tick / tpb for o in ons]
    for i, o in enumerate(ons):
        b = beats[i]
        g = grid_of(b)
        gap = b - last + 0.01
        before_rest = i + 1 == len(ons) or beats[i + 1] - b >= 0.99
        if d == "hard":
            ok = g in ("beat", "8th", "trip") or gap >= 0.5
        elif d == "medium":
            ok = g in ("beat", "trip") or gap >= (1.25 if part == "bass" else 1.0) or before_rest
        elif part == "drums":
            ok = g == "beat" or gap >= 2.0 or before_rest
        else:
            ok = (g == "beat" and round(b) % 2 == 0) or gap >= (2.0 if part == "keys" else 3.0) or before_rest
        if not ok:
            continue
        lanes = drum_lanes(o.lanes, d, g) if part == "drums" else squeeze(part, o.lanes, d)
        if not lanes:
            continue
        last = b
        kept.append((o.tick, tuple(lanes), tail_rule(o, part, d, tpb)))
    return kept


def tail_rule(o: Onset, part: str, d: str, tpb: int) -> bool:
    """DifficultyReducer.Length: a lower difficulty keeps the tail of long notes only."""
    dur = o.end - o.tick
    if part == "drums" or dur <= tpb / 3:
        return dur > tpb / 3
    mn = (0.75 if part == "keys" else {"hard": 1.0}.get(d, 1.75)) * tpb
    return dur >= mn - tpb * 0.01


_LEGAL: dict = {}


def legal_shapes(part: str, d: str) -> np.ndarray:
    """Bool mask over the NSHAPE chord shapes a difficulty allows."""
    key = (part, d)
    if key not in _LEGAL:
        ok = np.zeros(NSHAPE, bool)
        for m in range(1, NSHAPE):
            lanes = [l for l in range(NL) if m >> l & 1]
            if part == "drums":
                ok[m] = 5 not in lanes and len([l for l in lanes if l != 0]) <= 2
            elif 5 in lanes:
                ok[m] = lanes == [5]
            else:
                ok[m] = squeeze(part, lanes, d) == lanes
        _LEGAL[key] = ok
    return _LEGAL[key]


def model_reduce(model, e: dict, ons: list[Onset], part: str, dev, thr: dict | None = None,
                 pred=None) -> dict[str, list[tuple[int, tuple, bool]]]:
    keep_p, shape_logit = pred if pred is not None else predict(model, e, part, dev)
    out = {}
    for k, d in enumerate(LOWER):
        legal = legal_shapes(part, d)
        t = (thr or {}).get(f"{part}/{d}", 0.5)
        rows = []
        for i, o in enumerate(ons):
            if keep_p[i, k] < t:
                continue
            lg = np.where(legal, shape_logit[i, k], -np.inf)
            m = int(lg.argmax())
            lanes = tuple(l for l in range(NL) if m >> l & 1)
            rows.append((o.tick, lanes, tail_rule(o, part, d, e["tpb"])))
        out[d] = rows
    return out


def predict(model, e: dict, part: str, dev) -> tuple[np.ndarray, np.ndarray]:
    """Keep probability (n, 3) and chord-shape logits (n, 3, NSHAPE), in overlapping windows."""
    import torch
    n = len(e["x"])
    k_all = np.zeros((n, 3), np.float32)
    s_all = np.zeros((n, 3, NSHAPE), np.float32)
    ctx = 128
    with torch.no_grad():
        for s in range(0, n, WIN - 2 * ctx):
            a = max(0, s - ctx)
            b = min(n, a + WIN)
            x = torch.from_numpy(e["x"][a:b][None]).to(dev)
            frac = torch.from_numpy(e["frac"][a:b][None]).to(dev)
            bib = torch.from_numpy(e["bib"][a:b][None]).to(dev)
            part_t = torch.tensor([PARTS.index(part)], device=dev)
            pad = torch.zeros((1, b - a), dtype=torch.bool, device=dev)
            k, sh = model(x, frac, bib, part_t, pad)
            k = k.float().sigmoid()[0].cpu().numpy()
            sh = sh.float()[0].cpu().numpy()
            lo, hi = s - a, min(s + WIN - 2 * ctx, n) - a
            k_all[a + lo:a + hi] = k[lo:hi]
            s_all[a + lo:a + hi] = sh[lo:hi]
    return k_all, s_all


def score(ref: list[Onset], gen: list[tuple[int, tuple, bool]], tol: int, tpb: int) -> np.ndarray:
    """[matched onsets, ref onsets, gen onsets, same colours, same tail]"""
    gen_ons = [Onset(t, l, t + (tpb if tail else 0), 0) for t, l, tail in gen]
    m = match(gen_ons, ref, tol)
    same = sum(1 for i, j in m.items() if tuple(sorted(gen_ons[i].lanes)) == tuple(sorted(ref[j].lanes)))
    tail = sum(1 for i, j in m.items() if gen[i][2] == ((ref[j].end - ref[j].tick) > tpb / 3))
    return np.array([len(m), len(ref), len(gen), same, tail], dtype=np.float64)


THRESHOLDS = (0.3, 0.35, 0.4, 0.45, 0.5, 0.55, 0.6, 0.65, 0.7)


def cmd_tune():
    """Keep threshold per part and difficulty that gives the best exact-note F1 on the val split."""
    import torch
    data = pickle.loads((OUT / "data.pkl").read_bytes())["val"]
    dev = "cuda" if torch.cuda.is_available() else "cpu"
    model = make_model().to(dev)
    model.load_state_dict(torch.load(OUT / "model.pt", map_location=dev))
    model.eval()
    acc = {}
    for e in data:
        song = pickle.loads((WORK / "charts" / f"{e['id']}.pkl").read_bytes())
        part, tpb = e["part"], song["tpb"]
        tmap = TempoMap(tpb, song["tempos"])
        ons = onsets(as_editor_sees(song["parts"][part]["expert"]), tmap)
        pred = predict(model, e, part, dev)
        refs = {d: onsets(as_editor_sees(song["parts"][part][d]), tmap) for k, d in enumerate(LOWER) if e["mask"][k]}
        for t in THRESHOLDS:
            gen = model_reduce(model, e, ons, part, dev, {f"{part}/{d}": t for d in LOWER}, pred)
            for d, ref in refs.items():
                key = (part, d, t)
                acc[key] = acc.get(key, 0) + score(ref, gen[d], max(1, tpb // 48), tpb)
    thr = {}
    for part in PARTS:
        for d in LOWER:
            best = max(THRESHOLDS, key=lambda t: 2 * acc[(part, d, t)][3] / max(1, acc[(part, d, t)][1] + acc[(part, d, t)][2])
                       if (part, d, t) in acc else 0)
            thr[f"{part}/{d}"] = best
            print(f"  {part:6s} {d:6s} umbral {best}")
    (OUT / "thresholds.json").write_text(json.dumps(thr, indent=1), encoding="utf-8")


def cmd_eval(split: str = "test"):
    import torch
    data = pickle.loads((OUT / "data.pkl").read_bytes())[split]
    dev = "cuda" if torch.cuda.is_available() else "cpu"
    model = make_model().to(dev)
    model.load_state_dict(torch.load(OUT / "model.pt", map_location=dev))
    model.eval()
    thr_file = OUT / "thresholds.json"
    thr = json.loads(thr_file.read_text(encoding="utf-8")) if thr_file.exists() else None
    acc = {}
    for e in data:
        song = pickle.loads((WORK / "charts" / f"{e['id']}.pkl").read_bytes())
        part = e["part"]
        tmap = TempoMap(song["tpb"], song["tempos"])
        tpb = song["tpb"]
        ons = onsets(as_editor_sees(song["parts"][part]["expert"]), tmap)
        gen_m = model_reduce(model, e, ons, part, dev, thr)
        for k, d in enumerate(LOWER):
            if not e["mask"][k]:
                continue
            ref = onsets(as_editor_sees(song["parts"][part][d]), tmap)
            tol = max(1, tpb // 48)
            for sysname, gen in (("reglas", rules_reduce(ons, part, d, tpb)), ("modelo", gen_m[d])):
                key = (part, d, sysname)
                acc[key] = acc.get(key, 0) + score(ref, gen, tol, tpb)
    print(f"\n=== {split}: ataques F1 · colores iguales (de los acertados) · nota exacta F1 · cola bien")
    rows = []
    for part in PARTS:
        for d in LOWER:
            line = f"  {part:6s} {d:6s}"
            for sysname in ("reglas", "modelo"):
                a = acc.get((part, d, sysname))
                if a is None:
                    continue
                m, r, g, same, tail = a
                f1 = 2 * m / max(1, r + g)
                exact = 2 * same / max(1, r + g)
                line += f"   {sysname}: F1 {f1:.3f} · color {same / max(1, m):.3f} · exacta {exact:.3f} · cola {tail / max(1, m):.3f}"
                rows.append({"part": part, "diff": d, "system": sysname, "f1": f1, "colour": same / max(1, m),
                             "exact": exact, "tail": tail / max(1, m)})
            print(line)
    (OUT / f"eval_{split}.json").write_text(json.dumps(rows, indent=1), encoding="utf-8")


REPO = Path(__file__).resolve().parents[2]
MODELS = REPO / "tools" / "vocalai" / "models"
FIXTURE = REPO / "MidiLyricEditor.Tests" / "TestData" / "learned_reducer.json"


def cmd_export():
    """model.pt → tools/vocalai/models/reducer.onnx + reducer.json (what the editor and the generator
    load), checked against PyTorch, plus the test fixture for the C# side (cmd_fixture)."""
    import datetime
    import onnxruntime as ort
    import torch
    torch.backends.mha.set_fastpath_enabled(False)
    model = make_model()
    model.load_state_dict(torch.load(OUT / "model.pt", map_location="cpu"))
    model.eval()

    import torch.nn.functional as F

    class Export(torch.nn.Module):
        """The same weights with an attention written out by hand: nn.MultiheadAttention's traced
        reshapes keep the example's length, this one works for any number of onsets."""

        def __init__(self, m):
            super().__init__()
            self.m = m

        def layer(self, lyr, h):
            a = lyr.self_attn
            nh = a.num_heads
            y = lyr.norm1(h)
            qkv = F.linear(y, a.in_proj_weight, a.in_proj_bias)
            q, k, v = qkv.chunk(3, dim=-1)
            B, d = h.shape[0], h.shape[2]
            q, k, v = (t.reshape(B, -1, nh, d // nh).transpose(1, 2) for t in (q, k, v))
            att = torch.softmax(q @ k.transpose(-1, -2) / math.sqrt(d // nh), dim=-1)
            o = (att @ v).transpose(1, 2).reshape(B, -1, d)
            h = h + a.out_proj(o)
            return h + lyr.linear2(F.relu(lyr.linear1(lyr.norm2(h))))

        def forward(self, x, frac, bib, part):
            m = self.m
            h = m.inp(x) + m.frac(frac) + m.bib(bib) + m.part(part)[:, None, :]
            for lyr in m.enc.layers:
                h = self.layer(lyr, h)
            h = m.norm(h)
            o = m.head(h)
            o = o.reshape(o.shape[0], -1, 3, 1 + NSHAPE)
            return o[..., 0], o[..., 1:]

    MODELS.mkdir(parents=True, exist_ok=True)
    onnx_path = MODELS / "reducer.onnx"
    L = 300
    ex = (torch.randn(1, L, NF), torch.randint(0, 48, (1, L)), torch.randint(0, 8, (1, L)), torch.tensor([0]))
    # eval() on the wrapper too: export puts back the wrapper's mode afterwards, and a fresh module is in
    # training mode — that would switch dropout on in the model checked below
    torch.onnx.export(Export(model).eval(), ex, str(onnx_path), input_names=["x", "frac", "bib", "part"],
                      output_names=["keep", "shape"], dynamic_axes={"x": {1: "n"}, "frac": {1: "n"}, "bib": {1: "n"},
                                                                    "keep": {1: "n"}, "shape": {1: "n"}},
                      opset_version=17, dynamo=False)
    sess = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    data = pickle.loads((OUT / "data.pkl").read_bytes())
    worst = 0.0
    for e in data["test"][:20]:
        n = min(WIN, len(e["x"]))
        feeds = {"x": e["x"][None, :n], "frac": e["frac"][None, :n], "bib": e["bib"][None, :n],
                 "part": np.array([PARTS.index(e["part"])], np.int64)}
        k_o, s_o = sess.run(["keep", "shape"], feeds)
        with torch.no_grad():
            k_t, s_t = model(*(torch.from_numpy(feeds[k]) for k in ("x", "frac", "bib", "part")),
                             torch.zeros((1, n), dtype=torch.bool))
        worst = max(worst, float(np.abs(k_o - k_t.numpy()).max()), float(np.abs(s_o - s_t.numpy()).max()))
    print(f"ONNX = PyTorch hasta {worst:.2e}; {onnx_path.stat().st_size / 1e6:.1f} MB")
    if worst > 1e-3:
        raise SystemExit("la exportación no coincide")

    thr_file = OUT / "thresholds.json"
    thr = json.loads(thr_file.read_text(encoding="utf-8")) if thr_file.exists() else {}
    ev = OUT / "eval_test.json"
    man = json.loads((WORK / "manifest.json").read_text(encoding="utf-8"))
    meta = {"version": 1, "features": NF, "window": WIN, "context": 128, "parts": list(PARTS), "lower": list(LOWER),
            "thresholds": thr, "trained": datetime.date.today().isoformat(),
            "songs": sum(1 for r in man if r.get("split") == "train"),
            "test": json.loads(ev.read_text(encoding="utf-8")) if ev.exists() else []}
    (MODELS / "reducer.json").write_text(json.dumps(meta, indent=1), encoding="utf-8")

    cmd_fixture()


def invented_song() -> dict:
    """A made-up guitar and drums chart for the C# test: two tempos, a 3/4 stretch, chords, HOPOs, tails, toms."""
    import random
    from library import NOTE
    rng, tpb = random.Random(20), 480
    guitar, drums = [], []
    lane = 2
    for beat in range(240):
        t0 = beat * tpb
        for t in range(t0, t0 + tpb, tpb // 3 if beat % 16 == 7 else rng.choice((tpb, tpb // 2, tpb // 2, tpb // 4))):
            if rng.random() < 0.12:
                continue
            lane = min(4, max(0, lane + rng.choice((-2, -1, -1, 0, 1, 1, 2))))
            chord = {lane, min(4, lane + rng.choice((1, 2)))} if t == t0 and rng.random() < 0.4 else {lane}
            end = t + (tpb * 3 // 4 if t == t0 and rng.random() < 0.15 else tpb // 8)
            flags = F_HOPO if t != t0 and rng.random() < 0.1 else 0
            guitar += [(t, end, l, flags) for l in sorted(chord)]
        for i in range(4 if beat % 16 == 15 else 2):
            t = t0 + i * tpb // (4 if beat % 16 == 15 else 2)
            hits = {(3, F_TOM)} if beat % 16 == 15 else {(2, 0)}
            if i == 0:
                hits.add((1 if beat % 2 else 0, 0))
            drums += [(t, t + tpb // 8, l, f) for l, f in sorted(hits)]
    return {"id": "invented", "folder": "Invented song", "tpb": tpb,
            "tempos": [(0, 500_000), (96 * tpb, 422_535)], "sigs": [(0, 4, 4), (160 * tpb, 3, 4)],
            "parts": {"guitar": {"expert": np.array(guitar, NOTE)}, "drums": {"expert": np.array(drums, NOTE)}}}


def cmd_fixture():
    """What this side computes from an invented chart with the exported model → the C# test fixture."""
    import onnxruntime as ort
    import torch
    sess = ort.InferenceSession(str(MODELS / "reducer.onnx"), providers=["CPUExecutionProvider"])
    thr = json.loads((MODELS / "reducer.json").read_text(encoding="utf-8"))["thresholds"]

    def model(x, frac, bib, part, _pad):
        out = sess.run(["keep", "shape"], {"x": x.numpy(), "frac": frac.numpy(), "bib": bib.numpy(), "part": part.numpy()})
        return tuple(torch.from_numpy(o) for o in out)

    song = invented_song()
    tmap = TempoMap(song["tpb"], song["tempos"])
    cases = []
    for part in ("guitar", "drums"):
        notes = as_editor_sees(song["parts"][part]["expert"])
        ons = onsets(notes, tmap)
        x, frac, bib = features(ons, song, tmap)
        gen = model_reduce(model, {"x": x, "frac": frac, "bib": bib, "tpb": song["tpb"]}, ons, part, "cpu", thr)
        cases.append({
            "song": song["folder"], "part": part, "tpb": song["tpb"],
            "tempos": [[int(t), int(u)] for t, u in song["tempos"]],
            "sigs": [[int(t), int(n), int(d)] for t, n, d in song["sigs"]],
            "notes": [[round(float(tmap.ms(n["start"])), 4), round(float(tmap.ms(n["end"])), 4), int(n["lane"]),
                       bool(n["flags"] & F_HOPO), bool(n["flags"] & F_TOM)] for n in notes],
            "features": np.round(x, 5).tolist(), "frac": frac.tolist(), "bib": bib.tolist(),
            "expected": {d: [[round(float(tmap.ms(t)), 4), list(l)] for t, l, _ in gen[d]] for d in LOWER},
        })
        print(part, len(ons), {d: len(gen[d]) for d in LOWER})
    FIXTURE.parent.mkdir(parents=True, exist_ok=True)
    FIXTURE.write_text(json.dumps({"cases": cases}), encoding="utf-8")


if __name__ == "__main__":
    argv = sys.argv[1:]
    cmd = argv[0] if argv else "eval"
    if cmd == "data":
        cmd_data()
    elif cmd == "train":
        cmd_train(int(argv[argv.index("--epochs") + 1]) if "--epochs" in argv else 30)
    elif cmd == "tune":
        cmd_tune()
    elif cmd == "fixture":
        cmd_fixture()
    elif cmd == "export":
        cmd_export()
    elif cmd == "eval":
        cmd_eval(argv[argv.index("--split") + 1] if "--split" in argv else "test")
