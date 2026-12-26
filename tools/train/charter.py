"""
Step 3 — the charter: from what the song sounds like (features.py) to the Expert chart, the way the
official charters write it. Positions are the 12-per-beat grid of the song's tempo map; at each one the
model says which chord sits there (0 = nothing, else the 5-lane mask) for guitar, bass, drums or keys,
plus whether the note has a tail (and, on drums, which pads are toms).

    python charter.py pack                 # features + targets of every song → _work/charter/*.npy
    python charter.py train [--epochs N]   # → _work/charter/model.pt
    python charter.py eval [--split test]  # onsets / colours per part against the official charts
    python charter.py bench                # the bench songs from the mix + Demucs stems (what a user has)
                                           #   → tools/bench/_work/... as label «charter»

Inputs per position (packed, normalised): MERT reduced to 256 dims with PCA (fitted on train songs), the
mix log-mel (64), per-stem energy + onset strength (6 × 2) and which stems exist. Stems are dropped at
random while training, so the model also works from the mix alone or from separated stems.
"""
from __future__ import annotations

import json
import math
import pickle
import sys
import time
from pathlib import Path

import numpy as np

from library import F_TOM, WORK, TempoMap, bar_starts

FEAT = WORK / "features"
OUT = WORK / "charter"
PARTS = ("guitar", "bass", "drums", "keys")
PCA_DIM = 256
NMEL, NSTEM = 64, 6
DIN = PCA_DIM + NMEL + NSTEM * 2
NSHAPE = 32                        # 5 lanes; 0 = no note
PER_BEAT = 12
WIN = 384                          # 32 beats


# ── pack ──────────────────────────────────────────────────────────────────

def _song_targets(song: dict, ticks: np.ndarray) -> tuple[np.ndarray, np.ndarray, list[str]]:
    """(N, 4) chord masks and (N, 4) aux bits (1 tail, 2/4/8 tom on lane 2/3/4) of every part's Expert."""
    n = len(ticks)
    step = song["tpb"] / PER_BEAT
    shape = np.zeros((n, len(PARTS)), np.uint8)
    aux = np.zeros((n, len(PARTS)), np.uint8)
    have = []
    for k, part in enumerate(PARTS):
        notes = song["parts"].get(part, {}).get("expert")
        if notes is None:
            continue
        notes = notes[(notes["lane"] <= 4)]
        if len(notes) < 50:
            continue
        have.append(part)
        idx = np.round(notes["start"] / step).astype(np.int64)
        ok = (idx >= 0) & (idx < n)
        for nt, i in zip(notes[ok], idx[ok]):
            lane = int(nt["lane"])
            shape[i, k] |= 1 << lane
            if part != "drums" and nt["end"] - nt["start"] > song["tpb"] / 3:
                aux[i, k] |= 1
            if part == "drums" and nt["flags"] & F_TOM and lane >= 2:
                aux[i, k] |= 1 << (lane - 1)
    return shape, aux, have


def _bib(song: dict, ticks: np.ndarray) -> np.ndarray:
    bars = bar_starts(song, int(ticks[-1]) + 1)
    i = np.clip(np.searchsorted(bars, ticks + 1e-6, side="right") - 1, 0, len(bars) - 1)
    return np.clip(np.floor((ticks - bars[i]) / song["tpb"] + 1e-6), 0, 7).astype(np.int8)


def cmd_pack():
    man = json.loads((WORK / "manifest.json").read_text(encoding="utf-8"))
    rows = [r for r in man if "error" not in r and (FEAT / f"{r['id']}.npz").exists()]
    OUT.mkdir(parents=True, exist_ok=True)
    t0 = time.time()

    # PCA of MERT on a sample of train positions
    rng = np.random.default_rng(0)
    train_ids = [r["id"] for r in rows if r["split"] == "train"]
    sample = []
    for sid in rng.choice(train_ids, size=min(300, len(train_ids)), replace=False):
        with np.load(FEAT / f"{sid}.npz") as f:
            m = f["mert"]
        sample.append(m[rng.choice(len(m), size=min(800, len(m)), replace=False)].astype(np.float32))
    X = np.concatenate(sample)
    mean = X.mean(0)
    _, s, vt = np.linalg.svd(X - mean, full_matrices=False)
    comps = vt[:PCA_DIM].astype(np.float32)
    var = float((s[:PCA_DIM] ** 2).sum() / (s ** 2).sum())
    print(f"PCA de MERT: {PCA_DIM} dimensiones guardan el {var:.1%} de la varianza ({time.time() - t0:.0f} s)", flush=True)

    total = 0
    sizes = []
    for r in rows:
        with np.load(FEAT / f"{r['id']}.npz") as f:
            sizes.append(len(f["ticks"]))
    total = int(sum(sizes))
    feats = np.lib.format.open_memmap(OUT / "feats.npy", mode="w+", dtype=np.float16, shape=(total, DIN))
    pos = np.lib.format.open_memmap(OUT / "pos.npy", mode="w+", dtype=np.int8, shape=(total, 2))
    tgt = np.lib.format.open_memmap(OUT / "shape.npy", mode="w+", dtype=np.uint8, shape=(total, len(PARTS)))
    aux = np.lib.format.open_memmap(OUT / "aux.npy", mode="w+", dtype=np.uint8, shape=(total, len(PARTS)))
    index = []
    at = 0
    acc_sum = np.zeros(NMEL + NSTEM * 2)
    acc_sq = np.zeros(NMEL + NSTEM * 2)
    acc_n = 0
    for k, (r, n) in enumerate(zip(rows, sizes)):
        song = pickle.loads((WORK / "charts" / f"{r['id']}.pkl").read_bytes())
        with np.load(FEAT / f"{r['id']}.npz") as f:
            m = (f["mert"].astype(np.float32) - mean) @ comps.T
            rest = np.concatenate([f["mel"].astype(np.float32), f["stems"].astype(np.float32).reshape(n, -1)], axis=1)
            ticks = f["ticks"].astype(np.float64)
            mask = f["stem_mask"]
        shp, ax, have = _song_targets(song, ticks)
        feats[at:at + n, :PCA_DIM] = m.astype(np.float16)
        feats[at:at + n, PCA_DIM:] = rest.astype(np.float16)
        frac = np.round((ticks % song["tpb"]) / song["tpb"] * PER_BEAT).astype(np.int64) % PER_BEAT
        pos[at:at + n, 0] = frac
        pos[at:at + n, 1] = _bib(song, ticks)
        tgt[at:at + n] = shp
        aux[at:at + n] = ax
        if r["split"] == "train":
            acc_sum += rest.sum(0)
            acc_sq += (rest.astype(np.float64) ** 2).sum(0)
            acc_n += n
        index.append({"id": r["id"], "folder": r["folder"], "split": r["split"], "start": at, "n": n,
                      "stems": [bool(x) for x in mask], "parts": have, "genre": r.get("genre", "")})
        at += n
        if (k + 1) % 250 == 0:
            print(f"  {k + 1}/{len(rows)}  {time.time() - t0:.0f} s", flush=True)
    feats.flush()
    mu = acc_sum / acc_n
    sd = np.sqrt(np.maximum(acc_sq / acc_n - mu ** 2, 1e-6))
    np.savez(OUT / "norm.npz", pca_mean=mean, pca_comps=comps, rest_mu=mu.astype(np.float32), rest_sd=sd.astype(np.float32),
             mert_sd=np.sqrt(s[:PCA_DIM] ** 2 / len(X)).astype(np.float32))
    (OUT / "index.json").write_text(json.dumps(index), encoding="utf-8")
    print(f"listo: {total / 1e6:.1f} M posiciones, {len(index)} canciones, {time.time() - t0:.0f} s")


# ── model ─────────────────────────────────────────────────────────────────

def make_model(d: int = 256, layers: int = 6, heads: int = 8):
    import torch
    import torch.nn as nn

    class Charter(nn.Module):
        def __init__(self):
            super().__init__()
            self.inp = nn.Sequential(nn.Linear(DIN + NSTEM, d), nn.GELU(), nn.Linear(d, d))
            self.frac = nn.Embedding(PER_BEAT, d)
            self.bib = nn.Embedding(8, d)
            self.part = nn.Embedding(len(PARTS), d)
            self.pos = nn.Parameter(torch.zeros(WIN, d))
            nn.init.normal_(self.pos, std=0.02)
            layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=0.1, batch_first=True, norm_first=True)
            self.enc = nn.TransformerEncoder(layer, layers, enable_nested_tensor=False)
            self.norm = nn.LayerNorm(d)
            self.shape = nn.Linear(d, NSHAPE)
            self.aux = nn.Linear(d, 4)                        # tail, tom on lane 2 / 3 / 4

        def forward(self, x, frac, bib, part):
            L = x.shape[1]
            h = self.inp(x) + self.frac(frac) + self.bib(bib) + self.part(part)[:, None, :] + self.pos[:L]
            h = self.norm(self.enc(h))
            return self.shape(h), self.aux(h)

    return Charter()


class Data:
    """The packed arrays (memory-mapped) + per-song index, normalised on the fly."""

    def __init__(self, ram: bool = False):
        # training reads random windows all over the 10 GB: from RAM, not from the hard disk
        self.feats = np.load(OUT / "feats.npy", mmap_mode=None if ram else "r")
        self.pos = np.load(OUT / "pos.npy")
        self.shape = np.load(OUT / "shape.npy")
        self.aux = np.load(OUT / "aux.npy")
        self.index = json.loads((OUT / "index.json").read_text(encoding="utf-8"))
        nz = np.load(OUT / "norm.npz")
        self.mert_sd = nz["mert_sd"]
        self.mu, self.sd = nz["rest_mu"], nz["rest_sd"]

    def items(self, split: str) -> list[tuple[dict, int]]:
        return [(s, PARTS.index(p)) for s in self.index if s["split"] == split for p in s["parts"]]

    def window(self, s: dict, a: int, b: int, drop_stems: np.ndarray | None = None) -> np.ndarray:
        """(b - a, DIN + NSTEM) inputs of a song's positions a..b (mask of present stems appended)."""
        f = np.asarray(self.feats[s["start"] + a:s["start"] + b], dtype=np.float32)
        return normalise(f, np.array(s["stems"], np.float32), self.mert_sd, self.mu, self.sd, drop_stems)


def normalise(f: np.ndarray, mask: np.ndarray, mert_sd, mu, sd, drop: np.ndarray | None = None) -> np.ndarray:
    """Packed features (PCA'd MERT, mel, stems) → model input: scaled, absent / dropped stems zeroed,
    the stem mask appended."""
    f = f.astype(np.float32, copy=True)
    f[:, :PCA_DIM] /= mert_sd
    f[:, PCA_DIM:] = (f[:, PCA_DIM:] - mu) / sd
    if drop is not None:
        mask = mask * (1 - drop)
    st = f[:, PCA_DIM + NMEL:].reshape(len(f), NSTEM, 2)
    st[:, mask == 0, :] = 0
    f[:, PCA_DIM + NMEL:] = st.reshape(len(f), -1)
    return np.concatenate([f, np.repeat(mask[None].astype(np.float32), len(f), 0)], axis=1)


def batches(data: Data, items, bs: int, rng: np.random.Generator, train: bool, steps: int | None = None):
    import torch
    if train:
        lens = np.array([s["n"] for s, _ in items], np.float64)
        p = lens / lens.sum()
    order = None if train else [(s, k, a) for s, k in items for a in range(0, s["n"], WIN)]
    nb = steps if train else math.ceil(len(order) / bs)
    for b in range(nb):
        if train:
            pick = rng.choice(len(items), size=bs, p=p)
            chunk = []
            for i in pick:
                s, k = items[i]
                a = int(rng.integers(0, max(1, s["n"] - WIN + 1)))
                chunk.append((s, k, a))
        else:
            chunk = order[b * bs:(b + 1) * bs]
        L = max(min(WIN, s["n"] - a) for s, _, a in chunk)
        B = len(chunk)
        x = np.zeros((B, L, DIN + NSTEM), np.float32)
        frac = np.zeros((B, L), np.int64)
        bib = np.zeros((B, L), np.int64)
        part = np.zeros(B, np.int64)
        y = np.full((B, L), -100, np.int64)
        ya = np.zeros((B, L, 4), np.float32)
        valid = np.zeros((B, L), np.float32)
        for i, (s, k, a) in enumerate(chunk):
            n = min(WIN, s["n"] - a)
            drop = None
            if train:
                r = rng.random()
                drop = np.ones(NSTEM, np.float32) if r < 0.35 else (rng.random(NSTEM) < 0.25).astype(np.float32) if r < 0.6 else None
            x[i, :n] = data.window(s, a, a + n, drop)
            g = s["start"] + a
            frac[i, :n] = data.pos[g:g + n, 0]
            bib[i, :n] = data.pos[g:g + n, 1]
            part[i] = k
            y[i, :n] = data.shape[g:g + n, k]
            ax = np.asarray(data.aux[g:g + n, k])
            ya[i, :n] = np.stack([(ax >> j) & 1 for j in range(4)], axis=1)
            valid[i, :n] = 1
        t = torch.from_numpy
        yield chunk, t(x), t(frac), t(bib), t(part), t(y), t(ya), t(valid)


def loss_fn(out, y, ya, part):
    import torch
    import torch.nn.functional as F
    sh, au = out
    ce = F.cross_entropy(sh.reshape(-1, NSHAPE), y.reshape(-1), ignore_index=-100)
    note = (y > 0).float()
    tail_m = note * (part[:, None] != PARTS.index("drums")).float()
    lt = (F.binary_cross_entropy_with_logits(au[..., 0], ya[..., 0], reduction="none") * tail_m).sum() / tail_m.sum().clamp(min=1)
    drum = note * (part[:, None] == PARTS.index("drums")).float()
    lanes = torch.stack([(y >> l) & 1 for l in (2, 3, 4)], dim=-1).float() * drum[..., None]
    ltom = (F.binary_cross_entropy_with_logits(au[..., 1:], ya[..., 1:], reduction="none") * lanes).sum() / lanes.sum().clamp(min=1)
    return ce + 0.3 * lt + 0.3 * ltom


def cmd_train(epochs: int = 40, steps: int = 2000):
    import threading
    import queue
    import torch
    t_load = time.time()
    data = Data(ram=True)
    print(f"datos en memoria en {time.time() - t_load:.0f} s", flush=True)
    train, val = data.items("train"), data.items("val")
    dev = "cuda"
    torch.manual_seed(0)
    model = make_model().to(dev)
    print(f"{sum(p.numel() for p in model.parameters()) / 1e6:.1f} M parámetros; {len(train)} partes de entrenamiento, "
          f"{len(val)} de validación", flush=True)
    opt = torch.optim.AdamW(model.parameters(), lr=4e-4, weight_decay=0.05)
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, max_lr=4e-4, total_steps=epochs * steps, pct_start=0.04)
    rng = np.random.default_rng(0)
    best, bad = 1e9, 0
    t0 = time.time()
    for ep in range(epochs):
        model.train()
        tot = 0.0
        q: queue.Queue = queue.Queue(maxsize=8)               # batches built on another thread meanwhile

        def producer(seed=int(rng.integers(1 << 30))):
            for item in batches(data, train, 24, np.random.default_rng(seed), True, steps):
                q.put(item)
            q.put(None)
        threading.Thread(target=producer, daemon=True).start()
        for _, x, frac, bib, part, y, ya, _v in iter(q.get, None):
            x, frac, bib, part, y, ya = (t.to(dev, non_blocking=True) for t in (x, frac, bib, part, y, ya))
            with torch.autocast("cuda", dtype=torch.bfloat16):
                out = model(x, frac, bib, part)
            loss = loss_fn([o.float() for o in out], y, ya, part)
            opt.zero_grad(set_to_none=True)
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
            opt.step()
            sched.step()
            tot += loss.item()
        vl, f1, col = validate(model, data, val, dev)
        print(f"época {ep + 1:2d}  train {tot / steps:.4f}  val {vl:.4f}  ataques F1 {f1:.3f}  color {col:.3f}  "
              f"{(time.time() - t0) / 60:.0f} min", flush=True)
        if vl < best - 1e-4:
            best, bad = vl, 0
            torch.save(model.state_dict(), OUT / "model.pt")
        else:
            bad += 1
            if bad >= 6:
                print("sin mejora en 6 épocas: paro", flush=True)
                break


def validate(model, data, items, dev) -> tuple[float, float, float]:
    import torch
    model.eval()
    tot, nb = 0.0, 0
    tp = fp = fn = same = 0
    with torch.no_grad():
        for _, x, frac, bib, part, y, ya, v in batches(data, items, 32, None, False):
            x, frac, bib, part, y, ya = (t.to(dev) for t in (x, frac, bib, part, y, ya))
            with torch.autocast("cuda", dtype=torch.bfloat16):
                out = model(x, frac, bib, part)
            out = [o.float() for o in out]
            tot += loss_fn(out, y, ya, part).item()
            nb += 1
            pred = out[0].argmax(-1)
            ok = y >= 0
            tp += int(((pred > 0) & (y > 0) & ok).sum())
            fp += int(((pred > 0) & (y == 0) & ok).sum())
            fn += int(((pred == 0) & (y > 0) & ok).sum())
            same += int(((pred == y) & (y > 0) & ok).sum())
    return tot / max(1, nb), 2 * tp / max(1, 2 * tp + fp + fn), same / max(1, tp)


# ── predict / eval ────────────────────────────────────────────────────────

def load_model(dev="cuda"):
    import torch
    model = make_model().to(dev)
    model.load_state_dict(torch.load(OUT / "model.pt", map_location=dev))
    model.eval()
    return model


def predict(model, x: np.ndarray, frac: np.ndarray, bib: np.ndarray, part: int, dev="cuda") -> tuple[np.ndarray, np.ndarray]:
    """Shape probabilities (n, NSHAPE) and aux probabilities (n, 4) over a whole song, overlapping windows."""
    import torch
    n = len(x)
    P = np.zeros((n, NSHAPE), np.float32)
    A = np.zeros((n, 4), np.float32)
    ctx = 48
    step = WIN - 2 * ctx
    with torch.no_grad():
        for s in range(0, n, step):
            a = max(0, s - ctx)
            b = min(n, a + WIN)
            t = lambda arr, dt: torch.from_numpy(np.ascontiguousarray(arr[a:b])[None]).to(dev, dt)
            with torch.autocast("cuda", dtype=torch.bfloat16):
                sh, au = model(t(x, torch.float32), t(frac, torch.long), t(bib, torch.long),
                               torch.tensor([part], device=dev))
            sh = torch.softmax(sh.float(), -1)[0].cpu().numpy()
            au = torch.sigmoid(au.float())[0].cpu().numpy()
            lo, hi = s - a, min(s + step, n) - a
            P[a + lo:a + hi] = sh[lo:hi]
            A[a + lo:a + hi] = au[lo:hi]
    return P, A


def decode(P: np.ndarray, thr: float) -> np.ndarray:
    """Chord mask per position (0 = nothing): a note where P(note) ≥ thr, its most likely chord."""
    note = 1 - P[:, 0]
    best = P[:, 1:].argmax(1) + 1
    out = np.where(note >= thr, best, 0)
    # one onset per 1/12 cluster: drop a note right next to a likelier one (the grid of 12 has 16ths and
    # triplets side by side; charters use one or the other)
    keep = out.copy()
    for i in np.nonzero(out)[0]:
        for j in (i - 1, i + 1):
            if 0 <= j < len(out) and out[j] and note[j] > note[i]:
                keep[i] = 0
    return keep


def song_inputs(data: Data, s: dict):
    g = s["start"]
    x = data.window(s, 0, s["n"])
    return x, np.asarray(data.pos[g:g + s["n"], 0], np.int64), np.asarray(data.pos[g:g + s["n"], 1], np.int64)


def score(pred: np.ndarray, ref: np.ndarray, tol: int = 1) -> np.ndarray:
    """[matched, ref onsets, pred onsets, same chord] with ± tol grid positions."""
    pi, ri = np.nonzero(pred)[0], np.nonzero(ref)[0]
    used = set()
    m = same = 0
    for i in pi:
        best = None
        for j in range(i - tol, i + tol + 1):
            if 0 <= j < len(ref) and ref[j] and j not in used and (best is None or abs(j - i) < abs(best - i)):
                best = j
        if best is not None:
            used.add(best)
            m += 1
            same += int(pred[i] == ref[best])
    return np.array([m, len(ri), len(pi), same], np.float64)


def cmd_eval(split="test"):
    data = Data()
    model = load_model()
    thr_file = OUT / "thresholds.json"
    if split == "val" or not thr_file.exists():
        thr = tune(model, data)
    else:
        thr = json.loads(thr_file.read_text(encoding="utf-8"))
    acc = {}
    for s, k in data.items(split):
        x, frac, bib = song_inputs(data, s)
        P, _ = predict(model, x, frac, bib, k)
        ref = np.asarray(data.shape[s["start"]:s["start"] + s["n"], k])
        acc[k] = acc.get(k, 0) + score(decode(P, thr[PARTS[k]]), ref)
    print(f"\n=== {split}: Expert desde el audio (posiciones ±1/12 de pulso)")
    rows = []
    for k, part in enumerate(PARTS):
        if k not in acc:
            continue
        m, r, p, same = acc[k]
        f1 = 2 * m / max(1, r + p)
        print(f"  {part:6s} ataques F1 {f1:.3f} (prec {m / max(1, p):.3f}, recall {m / max(1, r):.3f})  "
              f"acorde exacto {same / max(1, m):.3f}  nota exacta F1 {2 * same / max(1, r + p):.3f}  densidad {p / max(1, r):.2f}")
        rows.append({"part": part, "f1": f1, "chord": same / max(1, m), "exact": 2 * same / max(1, r + p)})
    (OUT / f"eval_{split}.json").write_text(json.dumps(rows, indent=1), encoding="utf-8")


def tune(model, data) -> dict:
    """Note threshold per part with the best onset F1 on the val split."""
    cand = np.arange(0.2, 0.75, 0.05)
    acc = {}
    for s, k in data.items("val"):
        x, frac, bib = song_inputs(data, s)
        P, _ = predict(model, x, frac, bib, k)
        ref = np.asarray(data.shape[s["start"]:s["start"] + s["n"], k])
        for t in cand:
            acc[(k, t)] = acc.get((k, t), 0) + score(decode(P, t), ref)
    thr = {}
    for k, part in enumerate(PARTS):
        best = max(cand, key=lambda t: (2 * acc[(k, t)][0] / max(1, acc[(k, t)][1] + acc[(k, t)][2])) if (k, t) in acc else 0)
        thr[part] = float(round(best, 2))
    (OUT / "thresholds.json").write_text(json.dumps(thr, indent=1), encoding="utf-8")
    print("umbrales:", thr)
    return thr


BENCH = Path(__file__).resolve().parents[1] / "bench"
MODELS = Path(__file__).resolve().parents[1] / "vocalai" / "models"


def cmd_export():
    """model.pt + norm + thresholds → tools/vocalai/models/charter.pt (fp16), charter_norm.npz, charter.json
    (what chartai.py loads through charter_model.py)."""
    import datetime
    import torch
    sd = torch.load(OUT / "model.pt", map_location="cpu")
    MODELS.mkdir(parents=True, exist_ok=True)
    torch.save({k: v.half() for k, v in sd.items()}, MODELS / "charter.pt")
    nz = np.load(OUT / "norm.npz")
    np.savez(MODELS / "charter_norm.npz", **{k: nz[k].astype(np.float32) for k in nz.files})
    meta = {"version": 1, "thresholds": json.loads((OUT / "thresholds.json").read_text(encoding="utf-8")),
            "trained": datetime.date.today().isoformat(), "per_beat": PER_BEAT, "window": WIN, "pca": PCA_DIM,
            "test": json.loads((OUT / "eval_test.json").read_text(encoding="utf-8"))}
    (MODELS / "charter.json").write_text(json.dumps(meta, indent=1), encoding="utf-8")
    for p in ("charter.pt", "charter_norm.npz", "charter.json"):
        print(f"  {p}: {(MODELS / p).stat().st_size / 1e6:.1f} MB")


def to_rows(chords: np.ndarray, A: np.ndarray, ms: np.ndarray, part: str) -> list[dict]:
    """Chord per grid position → chartai.json rows {t, len, lane, hopo}. A tail runs to just before the
    next note (at most two beats)."""
    rows = []
    idx = np.nonzero(chords)[0]
    beat_ms = np.diff(ms, append=ms[-1] + (ms[-1] - ms[-2])) * PER_BEAT
    for j, i in enumerate(idx):
        nxt = ms[idx[j + 1]] if j + 1 < len(idx) else ms[i] + 2 * beat_ms[i]
        ln = 0.0
        if part != "drums" and A[i, 0] >= 0.5:
            ln = max(0.0, min(nxt - ms[i] - beat_ms[i] / 8, 2 * beat_ms[i]))
        for lane in range(5):
            if chords[i] >> lane & 1:
                tom = part == "drums" and lane >= 2 and A[i, lane - 1] >= 0.5
                rows.append({"t": round(float(ms[i]), 1), "len": round(ln, 1), "lane": lane, "hopo": False, "tom": bool(tom)})
    return rows


def cmd_bench():
    """The bench songs from what a user has: the mix + the Demucs stems the generator made for them."""
    import soundfile as sf
    import features as FT
    if not (BENCH / "common.py").exists():
        raise SystemExit("bench: hace falta tools/bench, que no se publica")
    sys.path.insert(0, str(BENCH))
    import common
    import bass_bench
    man = json.loads((WORK / "manifest.json").read_text(encoding="utf-8"))
    by_name = {Path(r["folder"]).name: r for r in man if "error" not in r}
    nz = np.load(OUT / "norm.npz")
    thr = json.loads((OUT / "thresholds.json").read_text(encoding="utf-8"))
    model = load_model()
    mert = FT.Mert("cuda")
    jobs = []
    for name in common.SONGS:                                    # guitar bench: five Demucs stems + vocals
        d = common.song_dir(name)
        w = d / "ours_work"
        stems = {k: w / f"strum_{k}.wav" for k in ("drums", "bass", "guitar", "keys", "other")}
        stems["vocals"] = d / "voc_ours_mix_work" / "vocals.wav"
        jobs.append((name, d, stems, ("guitar", "bass", "drums")))
    for name in bass_bench.SONGS:                                # bass bench: what chartai kept (bass, drums)
        d = bass_bench.bdir(name)
        stems = {k: d / "work" / f"strum_{k}.wav" for k in ("bass", "drums")}
        jobs.append((name, d, stems, ("bass", "drums")))
    for name, d, stem_paths, parts in jobs:
        r = by_name.get(name)
        if r is None or not (d / "mix.wav").exists():
            print("  sin datos:", name)
            continue
        song = pickle.loads((WORK / "charts" / f"{r['id']}.pkl").read_bytes())
        stems = {k: FT.load(p) for k, p in stem_paths.items() if p.exists()}
        mix = FT.load(d / "mix.wav")
        a = FT.analyse(song, stems, mix)
        m = (mert.at(mix, a["ms"]).astype(np.float32) - nz["pca_mean"]) @ nz["pca_comps"].T
        n = len(a["ticks"])
        f = np.concatenate([m, a["mel"].astype(np.float32), a["stems"].astype(np.float32).reshape(n, -1)], axis=1)
        x = normalise(f, a["stem_mask"].astype(np.float32), nz["mert_sd"], nz["rest_mu"], nz["rest_sd"])
        ticks = a["ticks"].astype(np.float64)
        frac = (np.round((ticks % song["tpb"]) / song["tpb"] * PER_BEAT).astype(np.int64)) % PER_BEAT
        bib = _bib(song, ticks).astype(np.int64)
        out = {}
        for part in parts:
            P, A = predict(model, x, frac, bib, PARTS.index(part))
            out[part] = {"expert": to_rows(decode(P, thr[part]), A, a["ms"].astype(np.float64), part)}
        (d / "charter.json").write_text(json.dumps(out), encoding="utf-8")
        print(f"  {name}: " + ", ".join(f"{p} {len(out[p]['expert'])}" for p in parts), flush=True)


if __name__ == "__main__":
    argv = sys.argv[1:]
    cmd = argv[0] if argv else "eval"
    if cmd == "pack":
        cmd_pack()
    elif cmd == "train":
        cmd_train(int(argv[argv.index("--epochs") + 1]) if "--epochs" in argv else 40)
    elif cmd == "eval":
        cmd_eval(argv[argv.index("--split") + 1] if "--split" in argv else "test")
    elif cmd == "bench":
        cmd_bench()
    elif cmd == "export":
        cmd_export()
