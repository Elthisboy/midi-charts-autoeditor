"""
Harmony model, training (data: vocal_features.py → _work/vocal/feats, harmony_features.py → _work/harmony/feats).

    python harmony_model.py train [--epochs 30]   → _work/harmony/model.pt (best on val)
    python harmony_model.py eval --split val      tunes the presence thresholds → _work/harmony/thresholds.json
    python harmony_model.py eval --split test     scores per lead syllable vs unison and «a third above in the key»
    python harmony_model.py export                → tools/vocalai/models/harmony_charter.{pt,json} + _norm.npz

The network and the decoding live in tools/vocalai/harmony_charter.py (what the generator runs).
"""
from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "vocalai"))
from library import WORK  # noqa: E402
import vocal_charter as vc  # noqa: E402
import harmony_charter as hc  # noqa: E402

HW = WORK / "harmony"
VFEATS = WORK / "vocal" / "feats"
HFEATS = HW / "feats"
MODELS = Path(__file__).resolve().parents[1] / "vocalai" / "models"
MIN_AGREE = 0.4
ARCH = {"d": 256, "layers": 6, "heads": 4}
BASE = vc.DIM + hc.N_CQT        # audio features stored per frame (the melody is added on the fly)


def index() -> list[dict]:
    out, seen = [], set()
    f = HW / "index.jsonl"
    for line in f.read_text(encoding="utf-8").splitlines():
        if not line.strip():
            continue
        r = json.loads(line)
        if "error" in r or r["id"] in seen or not (HFEATS / f"{r['id']}.npz").exists():
            continue
        seen.add(r["id"])
        out.append(r)
    return out


def load_split(split: str, limit: int = 0):
    rows = [r for r in index() if r["split"] == split]
    if limit:
        rows = rows[:limit]
    total = sum(r["frames"] for r in rows)
    X = np.empty((total, BASE), np.float16)
    H = np.empty((total, 3), np.int8)            # h1, h2, h3
    On = np.empty(total, np.uint8)
    bounds, at, skipped = [], 0, 0
    for r in rows:
        v = np.load(VFEATS / f"{r['id']}.npz")["x"]
        d = np.load(HFEATS / f"{r['id']}.npz")
        h1 = d["h1"]
        sung = (h1 >= 1) & (h1 < vc.TALKY)
        if sung.sum() < 200 or float((v[sung, vc.N_SAL].astype(np.float32) > 0.5).mean()) < MIN_AGREE:
            skipped += 1
            continue
        n = min(len(v), len(d["cqt"]))
        X[at:at + n, :vc.DIM] = v[:n]
        X[at:at + n, vc.DIM:] = d["cqt"][:n]
        H[at:at + n, 0], H[at:at + n, 1], H[at:at + n, 2] = h1[:n], d["h2"][:n], d["h3"][:n]
        On[at:at + n] = d["on"][:n]
        bounds.append((at, at + n, r["id"], r.get("h3", 0) > 20))
        at += n
    if skipped:
        print(f"{split}: {skipped} canciones descartadas (stem sin voz o desfasado del chart)", flush=True)
    return X[:at], H[:at], On[:at], bounds


def full_features(x: np.ndarray, h1: np.ndarray) -> np.ndarray:
    return np.concatenate([x.astype(np.float32), hc.lead_onehot(h1).astype(np.float32)], axis=-1)


def norm_stats(X: np.ndarray, H: np.ndarray):
    rng = np.random.default_rng(0)
    idx = rng.choice(len(X), size=min(len(X), 1_500_000), replace=False)
    s = full_features(X[idx], H[idx, 0])
    mean, std = s.mean(0), s.std(0) + 1e-3
    mean[-hc.LEAD_DIM:], std[-hc.LEAD_DIM:] = 0.0, 1.0       # the melody stays a plain one-hot
    return mean.astype(np.float32), std.astype(np.float32)


# ── training ──────────────────────────────────────────────────────────────────

def shift_classes(c: np.ndarray, k: int, drop: int) -> np.ndarray:
    sung = (c >= 1) & (c < vc.TALKY)
    q = c.astype(np.int64) + k
    q[~sung] = c[~sung]
    q[sung & ((q < 1) | (q >= vc.TALKY))] = drop
    return q


def jitter_lead(h1: np.ndarray, rng) -> np.ndarray:
    """The generator's melody is not the official one: some notes a semitone or an octave off."""
    h = h1.copy()
    edges = np.flatnonzero(np.diff(h.astype(np.int16)) != 0) + 1
    runs = np.split(np.arange(len(h)), edges)
    for r in runs:
        c = int(h[r[0]])
        if 1 <= c < vc.TALKY and rng.random() < 0.08:
            q = c + int(rng.choice([-12, -1, 1, 12]))
            if 1 <= q < vc.TALKY:
                h[r] = q
    return h


def batches(X, H, On, bounds, mean, std, bs, rng, steps):
    W = hc.WINDOW
    starts = np.concatenate([np.arange(a, b - W - 37, 37) for a, b, _, _ in bounds if b - a > W + 37])
    has3 = np.zeros(len(X), bool)
    for a, b, _, h3 in bounds:
        has3[a:b] = h3
    for _ in range(steps):
        pick = rng.choice(starts, size=bs) + rng.integers(0, 37, size=bs)
        xs, t2s, t3s, ts = [], [], [], []
        for s in pick:
            x = X[s:s + W].astype(np.float32)
            h1, h2, h3 = H[s:s + W, 0], H[s:s + W, 1], H[s:s + W, 2]
            o = On[s:s + W]
            k = 0 if rng.random() < 0.4 else int(rng.integers(-3, 4))
            if k:
                sal = x[:, :vc.N_SAL]
                x[:, :vc.N_SAL] = np.roll(sal, k, axis=1)
                if k > 0:
                    x[:, :k] = 0
                else:
                    x[:, vc.N_SAL + k:vc.N_SAL] = 0
                c = x[:, vc.DIM:]
                floor = float(c.min())
                x[:, vc.DIM:] = np.roll(c, 3 * k, axis=1)
                if k > 0:
                    x[:, vc.DIM:vc.DIM + 3 * k] = floor
                else:
                    x[:, vc.DIM + hc.N_CQT + 3 * k:] = floor
            l1 = shift_classes(h1, k, 0) if k else h1.astype(np.int64)
            l1 = jitter_lead(l1, rng)
            t2 = shift_classes(h2, k, -100) if k else h2.astype(np.int64)
            t3 = shift_classes(h3, k, -100) if k else h3.astype(np.int64)
            if not has3[s]:
                t3 = np.full_like(t3, -100)
            x[:, vc.N_SAL + 1:vc.DIM] += float(rng.normal(0, 0.5))             # level of the mel
            xs.append(np.concatenate([x, hc.lead_onehot(l1.astype(np.int8)).astype(np.float32)], axis=1))
            t2s.append(t2); t3s.append(t3)
            t = np.stack([(o & 1) > 0, (o & 2) > 0], -1).astype(np.float32)
            ts.append(np.maximum(t, np.maximum(np.roll(t, 1, 0), np.roll(t, -1, 0))))
        x = (np.stack(xs) - mean) / std
        yield x.astype(np.float32), np.stack(t2s), np.stack(t3s), np.stack(ts)


def cmd_train(args):
    import torch
    dev = "cuda"
    t0 = time.time()
    X, H, On, bounds = load_split("train")
    Xv, Hv, Ov, bv = load_split("val")
    mean, std = norm_stats(X, H)
    np.savez(HW / "norm.npz", mean=mean, std=std)
    print(f"train {len(bounds)} canciones {len(X) / 1e6:.1f} M frames · val {len(bv)} · cargado en {time.time() - t0:.0f} s", flush=True)
    model = hc.make_model(**ARCH).to(dev)
    steps = int(len(X) / hc.WINDOW / args.bs)
    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=0.01)
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, max_lr=args.lr, total_steps=steps * args.epochs, pct_start=0.05)
    ce = torch.nn.CrossEntropyLoss(ignore_index=-100, label_smoothing=0.05)
    bce = torch.nn.BCEWithLogitsLoss(pos_weight=torch.tensor([6.0, 6.0], device=dev))
    rng = np.random.default_rng(1)
    best, bad = -1.0, 0
    for ep in range(args.epochs):
        model.train()
        tl, te = 0.0, time.time()
        for x, t2, t3, t in batches(X, H, On, bounds, mean, std, args.bs, rng, steps):
            x = torch.from_numpy(x).to(dev); t2 = torch.from_numpy(t2).to(dev); t3 = torch.from_numpy(t3).to(dev); t = torch.from_numpy(t).to(dev)
            with torch.autocast("cuda", dtype=torch.bfloat16):
                l2, l3, lo = model(x)
                loss = ce(l2.float().reshape(-1, vc.N_CLASS), t2.reshape(-1))
                if (t3 != -100).any():
                    loss = loss + ce(l3.float().reshape(-1, vc.N_CLASS), t3.reshape(-1))
                loss = loss + 0.3 * bce(lo.float(), t)
            opt.zero_grad(set_to_none=True)
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
            opt.step()
            sched.step()
            tl += loss.item()
        m = evaluate(model, Xv, Hv, bv, mean, std, dev)
        score = m["v2_nf1"] + 0.5 * m["v3_nf1"]
        print(f"ep {ep + 1}/{args.epochs} loss {tl / steps:.3f} · val V2: acuerdo {m['v2_agree']:.3f} presencia F1 {m['v2_f1']:.3f} "
              f"tono {m['v2_pitch']:.3f} notas F1 {m['v2_nf1']:.3f} · V3: notas F1 {m['v3_nf1']:.3f} acuerdo {m['v3_agree']:.3f} tono {m['v3_pitch']:.3f} · {(time.time() - te) / 60:.1f} min", flush=True)
        if score > best:
            best, bad = score, 0
            torch.save(model.state_dict(), HW / "model.pt")
        else:
            bad += 1
            if bad >= args.patience:
                print("val dejó de mejorar", flush=True)
                break
    print(f"mejor val {best:.3f} · {(time.time() - t0) / 60:.0f} min", flush=True)


# ── evaluation: per lead syllable, as the generator writes V2 / V3 ───────────

def lead_runs(h1: np.ndarray):
    """Runs of one melody class: (a, b, class) — the lead syllables (same-pitch neighbours merge)."""
    out, i, n = [], 0, len(h1)
    while i < n:
        if h1[i] == 0:
            i += 1
            continue
        j = i + 1
        while j < n and h1[j] == h1[i]:
            j += 1
        out.append((i, j, int(h1[i])))
        i = j
    return out


def ref_on_runs(h: np.ndarray, runs):
    """The official harmony on each lead run: (present, class)."""
    out = []
    for a, b, _ in runs:
        seg = h[a:b]
        present = (seg > 0).mean() >= 0.5
        cls = int(np.bincount(seg[seg > 0].astype(int), minlength=vc.N_CLASS).argmax()) if present else 0
        out.append((present, cls))
    return out


def est_on_runs(P: np.ndarray, runs, th: float):
    out = []
    for a, b, _ in runs:
        seg = P[a:b]
        present = float((1.0 - seg[:, 0]).mean()) >= th
        cls = int(seg[:, 1:].sum(axis=0).argmax()) + 1 if present else 0
        out.append((present, cls))
    return out


def score(ref, est):
    tp = sum(1 for (rp, _), (ep, _) in zip(ref, est) if rp and ep)
    fp = sum(1 for (rp, _), (ep, _) in zip(ref, est) if not rp and ep)
    fn = sum(1 for (rp, _), (ep, _) in zip(ref, est) if rp and not ep)
    pitch = sum(1 for (rp, rc), (ep, ec) in zip(ref, est) if rp and ep and rc == ec)
    agree = sum(1 for (rp, rc), (ep, ec) in zip(ref, est) if (not rp and not ep) or (rp and ep and rc == ec))
    return {"tp": tp, "fp": fp, "fn": fn, "pitch": pitch, "agree": agree, "n": len(ref)}


def summarize(acc):
    f1 = 2 * acc["tp"] / max(1, 2 * acc["tp"] + acc["fp"] + acc["fn"])
    # notes F1: a syllable counts only when the harmony is there AND on the right note
    nf1 = 2 * acc["pitch"] / max(1, 2 * acc["tp"] + acc["fp"] + acc["fn"])
    return {"agree": acc["agree"] / max(1, acc["n"]), "f1": f1, "pitch": acc["pitch"] / max(1, acc["tp"]), "nf1": nf1, "n": acc["n"]}


def third_above(runs, h1_all, k=2):
    """Baseline: every lead syllable harmonised a third (k scale steps) above, in the key of the song."""
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "bench"))
    maj, mnr = [0, 2, 4, 5, 7, 9, 11], [0, 2, 3, 5, 7, 8, 10]
    MAJ = [6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88]
    MIN = [6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17]
    h = np.zeros(12)
    for a, b, c in runs:
        if 1 <= c < vc.TALKY:
            h[(c - 1 + vc.LO) % 12] += b - a
    best = None
    for t in range(12):
        for mi, prof in ((False, MAJ), (True, MIN)):
            r = np.corrcoef(h, [prof[(i - t) % 12] for i in range(12)])[0, 1]
            if best is None or r > best[0]:
                best = (r, t, mi)
    _, t, mi = best
    offs = mnr if mi else maj
    out = []
    for a, b, c in runs:
        if not (1 <= c < vc.TALKY):
            out.append((True, c))
            continue
        m = c - 1 + vc.LO
        below = 0
        while (m - below - t) % 12 not in offs:
            below += 1
        rel = m - below - t
        o = rel // 12
        d = offs.index(rel - 12 * o)
        tg = d + k
        o2, d2 = tg // 7, tg % 7
        q = t + 12 * (o + o2) + offs[d2] + below
        out.append((True, q - vc.LO + 1 if vc.LO <= q <= vc.HI else 0))
    return out


def evaluate(model, X, H, bounds, mean, std, dev, th=None, baselines=False, per_song=False):
    model.eval()
    th = th or {"present2": 0.5, "present3": 0.5}
    acc = {k: {"tp": 0, "fp": 0, "fn": 0, "pitch": 0, "agree": 0, "n": 0} for k in ("v2", "v3", "uni2", "third2", "none2", "uni3", "none3")}
    songs = []
    for a, b, sid, has3 in bounds:
        x, h = X[a:b], H[a:b]
        feats = full_features(x, h[:, 0])
        P2, P3, _ = hc.predict(feats, model, mean, std, dev)
        runs = lead_runs(h[:, 0])
        r2, e2 = ref_on_runs(h[:, 1], runs), est_on_runs(P2, runs, th["present2"])
        s2 = score(r2, e2)
        for k, v in s2.items():
            acc["v2"][k] += v
        song = {"id": sid, "v2": round(s2["agree"] / max(1, s2["n"]), 3)}
        if baselines:
            for name, est in (("uni2", [(True, c) for _, _, c in runs]), ("third2", third_above(runs, h[:, 0])), ("none2", [(False, 0)] * len(runs))):
                for k, v in score(r2, est).items():
                    acc[name][k] += v
        if has3:
            r3, e3 = ref_on_runs(h[:, 2], runs), est_on_runs(P3, runs, th["present3"])
            s3 = score(r3, e3)
            for k, v in s3.items():
                acc["v3"][k] += v
            song["v3"] = round(s3["agree"] / max(1, s3["n"]), 3)
            if baselines:
                for name, est in (("uni3", [(True, c) for _, _, c in runs]), ("none3", [(False, 0)] * len(runs))):
                    for k, v in score(r3, est).items():
                        acc[name][k] += v
        songs.append(song)
    out = {}
    for name, a in acc.items():
        if a["n"]:
            for k, v in summarize(a).items():
                out[f"{name}_{k}"] = v
    for k in ("v2_agree", "v2_f1", "v2_pitch", "v2_nf1", "v3_agree", "v3_f1", "v3_pitch", "v3_nf1"):
        out.setdefault(k, 0.0)
    if per_song:
        out["songs"] = songs
    return out


def load_trained(dev):
    import torch
    model = hc.make_model(**ARCH)
    model.load_state_dict(torch.load(HW / "model.pt", map_location="cpu"))
    model.to(dev).eval()
    n = np.load(HW / "norm.npz")
    return model, n["mean"], n["std"]


def cmd_eval(args):
    dev = "cuda"
    model, mean, std = load_trained(dev)
    X, H, On, bounds = load_split(args.split)
    th_path = HW / "thresholds.json"
    if args.split == "val":
        best = {}
        for voice in ("2", "3"):
            top = None
            for p in (0.3, 0.4, 0.5, 0.6, 0.7):
                m = evaluate(model, X, H, bounds, mean, std, dev, {"present2": p, "present3": p})
                print(f"V{voice} presencia {p}: notas F1 {m[f'v{voice}_nf1']:.3f} acuerdo {m[f'v{voice}_agree']:.3f} F1 {m[f'v{voice}_f1']:.3f} tono {m[f'v{voice}_pitch']:.3f}", flush=True)
                if top is None or m[f"v{voice}_nf1"] > top[0]:
                    top = (m[f"v{voice}_nf1"], p)
            best[f"present{voice}"] = top[1]
        th_path.write_text(json.dumps(best), encoding="utf-8")
        print("mejor", best, flush=True)
    th = json.loads(th_path.read_text(encoding="utf-8")) if th_path.exists() else None
    m = evaluate(model, X, H, bounds, mean, std, dev, th, baselines=True, per_song=True)
    print(json.dumps({k: (round(v, 4) if isinstance(v, float) else v) for k, v in m.items() if k != "songs"}, indent=1), flush=True)
    (HW / f"eval_{args.split}.json").write_text(json.dumps(m, indent=1), encoding="utf-8")


def cmd_export(_args):
    import torch
    sd = torch.load(HW / "model.pt", map_location="cpu")
    torch.save({k: v.half() for k, v in sd.items()}, MODELS / "harmony_charter.pt")
    n = np.load(HW / "norm.npz")
    np.savez(MODELS / "harmony_charter_norm.npz", mean=n["mean"].astype(np.float32), std=n["std"].astype(np.float32))
    th = json.loads((HW / "thresholds.json").read_text(encoding="utf-8"))
    test = json.loads((HW / "eval_test.json").read_text(encoding="utf-8")) if (HW / "eval_test.json").exists() else {}
    meta = {"arch": ARCH, "thresholds": th, "frame_s": vc.FRAME_S,
            "test": {k: round(v, 4) for k, v in test.items() if isinstance(v, float)}}
    (MODELS / "harmony_charter.json").write_text(json.dumps(meta, indent=1), encoding="utf-8")
    print("exportado", MODELS / "harmony_charter.pt", flush=True)


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    t = sub.add_parser("train")
    t.add_argument("--epochs", type=int, default=30)
    t.add_argument("--bs", type=int, default=32)
    t.add_argument("--lr", type=float, default=4e-4)
    t.add_argument("--patience", type=int, default=8)
    e = sub.add_parser("eval")
    e.add_argument("--split", default="val")
    sub.add_parser("export")
    args = ap.parse_args()
    {"train": cmd_train, "eval": cmd_eval, "export": cmd_export}[args.cmd](args)


if __name__ == "__main__":
    main()
