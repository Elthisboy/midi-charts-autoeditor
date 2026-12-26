"""
Vocal model, training (data: vocal_features.py → _work/vocal/feats/*.npz).

    python vocal_model.py train [--epochs 30]     → _work/vocal/model.pt (best on val)
    python vocal_model.py eval --split val        tunes the decoding thresholds → _work/vocal/thresholds.json
    python vocal_model.py eval --split test       frame and note scores vs RMVPE alone
    python vocal_model.py export                  → tools/vocalai/models/vocal_charter.{pt,json} + _norm.npz

The network and the decoding live in tools/vocalai/vocal_charter.py (what the generator runs).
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

VW = WORK / "vocal"
FEATS = VW / "feats"
MODELS = Path(__file__).resolve().parents[1] / "vocalai" / "models"


OUT = VW                     # where the trained model goes (VW / "syl" for the syllable model)
SYL = False                  # --syllables: the model also gets the lyrics' syllables (vocal_charter.SYL_DIM)
DMX = VW / "dmx"             # the same songs, the voice separated by Demucs from the full mix (--source demucs)
MIXO = VW / "mixo"           # songs with no vocal stem at all, their mix separated by Demucs (more songs)
SOURCES = {"stem": (VW, FEATS), "dmx": (DMX, DMX / "feats"), "mixo": (MIXO, MIXO / "feats")}


def index(sources=("stem",)) -> list[dict]:
    out = []
    for src in sources:
        base, feats = SOURCES[src]
        seen = set()
        for f in sorted(base.glob("index_*.jsonl")):
            for line in f.read_text(encoding="utf-8").splitlines():
                if not line.strip():
                    continue
                r = json.loads(line)
                if "error" in r or r["id"] in seen or not (feats / f"{r['id']}.npz").exists():
                    continue
                seen.add(r["id"])
                r["path"] = str(feats / f"{r['id']}.npz")
                r["source"] = src
                out.append(r)
    return out


def sources_arg(s: str) -> tuple:
    return tuple(x for x in s.split(",") if x)


MIN_AGREE = 0.4   # share of the charted sung frames where the stem has a voice; below that it is not this chart's voice


def load_split(split: str, limit: int = 0, sources=("stem",)):
    """All songs of a split in three flat arrays (filled in place: no second copy in memory). Songs whose
    stem is silent or out of step with the chart (the voice is rarely there when the chart sings) are left out."""
    rows = [r for r in index(sources) if r["split"] == split]
    if limit:
        rows = rows[:limit]
    total = sum(r["frames"] for r in rows)
    X = np.empty((total, vc.DIM), np.float16)
    Pt = np.empty(total, np.int8)
    On = np.empty(total, np.uint8)
    bounds, at, skipped = [], 0, 0
    for r in rows:
        d = np.load(r["path"])
        x, p = d["x"], d["pitch"]
        sung = (p >= 1) & (p < vc.TALKY)
        if sung.sum() < 200 or float((x[sung, vc.N_SAL].astype(np.float32) > 0.5).mean()) < MIN_AGREE:
            skipped += 1
            continue
        n = len(x)
        X[at:at + n], Pt[at:at + n], On[at:at + n] = x, p, d["on"]
        bounds.append((at, at + n, r["id"] if r["source"] == "stem" else f"{r['id']}@{r['source']}"))
        at += n
    if skipped:
        print(f"{split}: {skipped} canciones descartadas (stem sin voz o desfasado del chart)", flush=True)
    return X[:at], Pt[:at], On[:at], bounds


def norm_stats(x: np.ndarray):
    rng = np.random.default_rng(0)
    s = x[rng.choice(len(x), size=min(len(x), 2_000_000), replace=False)].astype(np.float32)
    mean, std = s.mean(0), s.std(0) + 1e-3
    if SYL:                                  # the syllable channels stay as they are
        mean = np.concatenate([mean, np.zeros(vc.SYL_DIM, np.float32)])
        std = np.concatenate([std, np.ones(vc.SYL_DIM, np.float32)])
    return mean, std


def jitter_syllables(pairs, rng, n: int):
    """The aligner's syllables are not the chart's. Measured on the bench (the generator's aligned
    syllables against the official ones): starts ±30 ms with 8 % off by more than 100 ms; ends late,
    +86 ms in the median (p25 +38, p75 +151, p95 +340); 9 % of the syllables merged into the one before
    (a start missed), a few cut in two."""
    out = []
    for a, b in pairs:
        if out and rng.random() < 0.08:
            out[-1] = (out[-1][0], b + rng.normal(3, 3.5) + rng.exponential(2.5))
            continue
        a2 = a + (rng.normal(0, 1.5) if rng.random() < 0.8 else rng.normal(0, 4.5))
        b2 = b + rng.normal(2.5, 3.5) + rng.exponential(2.5)
        if b2 - a2 > 12 and rng.random() < 0.02:
            m = (a2 + b2) / 2
            out += [(a2, m), (m, b2)]
            continue
        out.append((a2, max(a2 + 1, b2)))
    return vc.syllable_frames(out, n)


def with_syllables(x: np.ndarray, pt: np.ndarray, on: np.ndarray, rng) -> np.ndarray:
    return np.concatenate([x, jitter_syllables(vc.syllables_from_targets(pt, on), rng, len(x))], axis=-1)


# ── training ──────────────────────────────────────────────────────────────────

def batches(X, Pt, On, bounds, mean, std, bs, rng, steps):
    """Random 512-frame windows inside songs, with a random pitch shift of −3..+3 semitones."""
    W = vc.WINDOW
    # every start leaves room for the random +0..36 offset below: a window never runs into the next song
    starts = np.concatenate([np.arange(a, b - W - 37, 37) for a, b, _ in bounds if b - a > W + 37])
    for _ in range(steps):
        pick = rng.choice(starts, size=bs)
        pick = pick + rng.integers(0, 37, size=bs)
        x = np.stack([X[s:s + W] for s in pick]).astype(np.float32)
        p = np.stack([Pt[s:s + W] for s in pick]).astype(np.int64)
        o = np.stack([On[s:s + W] for s in pick])
        shift = rng.integers(-3, 4, size=bs)
        shift[rng.random(bs) < 0.4] = 0
        for i, k in enumerate(shift):
            if k == 0:
                continue
            sal = x[i, :, :vc.N_SAL]
            x[i, :, :vc.N_SAL] = np.roll(sal, k, axis=1)
            if k > 0:
                x[i, :, :k] = 0
            else:
                x[i, :, vc.N_SAL + k:vc.N_SAL] = 0
            sung = (p[i] >= 1) & (p[i] < vc.TALKY)
            q = p[i] + k
            q[~sung] = p[i][~sung]
            q[sung & ((q < 1) | (q >= vc.TALKY))] = -100
            p[i] = q
        x[:, :, vc.N_SAL + 1:] += rng.normal(0, 0.5, size=(bs, 1, 1)).astype(np.float32)   # level of the mel
        x = (x - mean[:vc.DIM]) / std[:vc.DIM]
        if SYL:
            x = np.stack([with_syllables(x[i], Pt[s:s + W], On[s:s + W], rng) for i, s in enumerate(pick)]).astype(np.float32)
        # onsets: ±1 frame counts as a hit
        t = np.stack([(o & 1) > 0, (o & 2) > 0], -1).astype(np.float32)
        t = np.maximum(t, np.maximum(np.roll(t, 1, 1), np.roll(t, -1, 1)))
        yield x, p, t


def cmd_train(args):
    import torch
    dev = "cuda"
    t0 = time.time()
    src = sources_arg(args.sources)
    X, Pt, On, bounds = load_split("train", sources=src)
    Xv, Pv, Ov, bv = load_split("val", sources=src)
    mean, std = norm_stats(X)
    np.savez(OUT / "norm.npz", mean=mean, std=std)
    print(f"train {len(bounds)} songs {len(X) / 1e6:.1f} M frames · val {len(bv)} · loaded in {time.time() - t0:.0f} s", flush=True)
    model = make().to(dev)
    print(f"{sum(p.numel() for p in model.parameters()) / 1e6:.1f} M params", flush=True)
    steps = int(len(X) / vc.WINDOW / args.bs * 1.0)
    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=0.01)
    total = steps * args.epochs
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, max_lr=args.lr, total_steps=total, pct_start=0.05)
    ce = torch.nn.CrossEntropyLoss(ignore_index=-100, label_smoothing=0.05)
    bce = torch.nn.BCEWithLogitsLoss(pos_weight=torch.tensor([6.0, 6.0], device=dev))
    scaler = torch.amp.GradScaler()
    rng = np.random.default_rng(1)
    best, bad = -1.0, 0
    for ep in range(args.epochs):
        model.train()
        tl, te = 0.0, time.time()
        for x, p, t in batches(X, Pt, On, bounds, mean, std, args.bs, rng, steps):
            x = torch.from_numpy(x).to(dev); p = torch.from_numpy(p).to(dev); t = torch.from_numpy(t).to(dev)
            with torch.autocast("cuda", dtype=torch.bfloat16):
                lp, lo = model(x)
                loss = ce(lp.float().reshape(-1, vc.N_CLASS), p.reshape(-1)) + 0.5 * bce(lo.float(), t)
            opt.zero_grad(set_to_none=True)
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
            opt.step()
            sched.step()
            tl += loss.item()
        m = evaluate(model, Xv, Pv, Ov, bv, mean, std, dev)
        score = m["note_f1"]
        print(f"ep {ep + 1}/{args.epochs} loss {tl / steps:.3f} · val pitch {m['pitch_acc']:.3f} voicing {m['voicing_f1']:.3f} "
              f"notes F1 {m['note_f1']:.3f} · {(time.time() - te) / 60:.1f} min", flush=True)
        if score > best:
            best, bad = score, 0
            torch.save(model.state_dict(), OUT / "model.pt")
        else:
            bad += 1
            if bad >= args.patience:
                print("val stopped improving", flush=True)
                break
    print(f"best val notes F1 {best:.3f} · {(time.time() - t0) / 60:.0f} min", flush=True)


def make():
    return vc.make_model(**ARCH, in_dim=vc.DIM + (vc.SYL_DIM if SYL else 0))


def set_arch(spec: str):
    """--arch 384,8: width and transformer layers (64 per head); kept in OUT/arch.json for eval and export."""
    global ARCH
    if spec:
        d, layers = (int(z) for z in spec.split(","))
        ARCH = {"d": d, "layers": layers, "heads": d // 64}
        (OUT / "arch.json").write_text(json.dumps(ARCH), encoding="utf-8")
    elif (OUT / "arch.json").exists():
        ARCH = json.loads((OUT / "arch.json").read_text(encoding="utf-8"))


ARCH = {"d": 256, "layers": 6, "heads": 4}


# ── evaluation ────────────────────────────────────────────────────────────────

def ref_notes(Pt, On):
    """Official notes of one song from the frame targets: (start frame, end frame, class)."""
    out, i, n = [], 0, len(Pt)
    while i < n:
        if Pt[i] == 0:
            i += 1
            continue
        j = i + 1
        while j < n and Pt[j] == Pt[i] and not (On[j] & 1):
            j += 1
        out.append((i, j, int(Pt[i])))
        i = j
    return out


def note_f1(ref, est, tol_frames=5):
    """Onset within ±100 ms and exact pitch (talkies match any talky)."""
    used = set()
    hit = 0
    starts = [r[0] for r in ref]
    import bisect
    for s, e, c in est:
        k = bisect.bisect_left(starts, s - tol_frames)
        while k < len(ref) and ref[k][0] <= s + tol_frames:
            if k not in used and ref[k][2] == c:
                used.add(k); hit += 1
                break
            k += 1
    p = hit / max(1, len(est)); r = hit / max(1, len(ref))
    return 2 * p * r / max(1e-9, p + r), hit, len(ref), len(est)


def est_classes(notes):
    out = []
    for nt in notes:
        a = int(round(nt["start"] / vc.FRAME_S)); b = int(round(nt["end"] / vc.FRAME_S))
        out.append((a, b, vc.TALKY if nt.get("talky") else nt["midi"] - vc.LO + 1))
    return out


def evaluate(model, X, Pt, On, bounds, mean, std, dev, th=None, rmvpe_baseline=False, per_song=False):
    model.eval()
    th = th or {"voiced": 0.5, "onset": 0.5}
    agg = {"hit": 0, "ref": 0, "est": 0, "pv": 0, "pc": 0, "tp": 0, "fp": 0, "fn": 0, "bh": 0}
    songs = []
    for a, b, sid in bounds:
        x, pt, on = X[a:b], Pt[a:b], On[a:b]
        if SYL:                                          # the same jitter every time: comparable epochs
            x = with_syllables(x.astype(np.float32), pt, on, np.random.default_rng(a))
        P, O = vc.predict(x, model, mean, std, dev)
        sung = (pt >= 1) & (pt < vc.TALKY)
        voiced = (1 - P[:, 0]) >= th["voiced"]
        best = P[:, 1:vc.TALKY].argmax(1) + 1
        agg["pv"] += int(sung.sum())
        agg["pc"] += int((sung & voiced & (best == pt)).sum())
        if rmvpe_baseline:
            sal = x[:, :vc.N_SAL].astype(np.float32)
            rb = sal.argmax(1) + vc.SAL_LO - vc.LO + 1
            agg["bh"] += int((sung & (x[:, vc.N_SAL].astype(np.float32) > 0.5) & (rb == pt)).sum())
        t = pt > 0
        agg["tp"] += int((t & voiced).sum()); agg["fp"] += int((~t & voiced).sum()); agg["fn"] += int((t & ~voiced).sum())
        f, hit, nr, ne = note_f1(ref_notes(pt, on), est_classes(vc.decode(P, O, th["voiced"], th["onset"])))
        agg["hit"] += hit; agg["ref"] += nr; agg["est"] += ne
        songs.append((sid, round(f, 3)))
    p = agg["hit"] / max(1, agg["est"]); r = agg["hit"] / max(1, agg["ref"])
    out = {
        "note_f1": 2 * p * r / max(1e-9, p + r), "note_p": p, "note_r": r,
        "pitch_acc": agg["pc"] / max(1, agg["pv"]),
        "voicing_f1": 2 * agg["tp"] / max(1, 2 * agg["tp"] + agg["fp"] + agg["fn"]),
    }
    if rmvpe_baseline:
        out["rmvpe_pitch_acc"] = agg["bh"] / max(1, agg["pv"])
    if per_song:
        out["songs"] = songs
    return out


def load_trained(dev):
    import torch
    model = make()
    model.load_state_dict(torch.load(OUT / "model.pt", map_location="cpu"))
    model.to(dev).eval()
    n = np.load(OUT / "norm.npz")
    return model, n["mean"], n["std"]


def cmd_eval(args):
    dev = "cuda"
    model, mean, std = load_trained(dev)
    X, Pt, On, bounds = load_split(args.split, sources=sources_arg(args.sources))
    th_path = OUT / "thresholds.json"
    if args.split == "val":
        best = None
        for v in (0.45, 0.55, 0.65, 0.75, 0.85):
            for o in (0.5, 0.6, 0.7, 0.8, 0.9):
                m = evaluate(model, X, Pt, On, bounds, mean, std, dev, {"voiced": v, "onset": o})
                print(f"voiced {v} onset {o}: notes F1 {m['note_f1']:.3f} (P {m['note_p']:.3f} R {m['note_r']:.3f})", flush=True)
                if best is None or m["note_f1"] > best[0]:
                    best = (m["note_f1"], {"voiced": v, "onset": o})
        th_path.write_text(json.dumps(best[1]), encoding="utf-8")
        print("best", best, flush=True)
    th = json.loads(th_path.read_text(encoding="utf-8")) if th_path.exists() else None
    m = evaluate(model, X, Pt, On, bounds, mean, std, dev, th, rmvpe_baseline=True, per_song=True)
    print(json.dumps({k: (round(v, 4) if isinstance(v, float) else v) for k, v in m.items() if k != "songs"}), flush=True)
    tag = "" if sources_arg(args.sources) == ("stem",) else "_" + "_".join(sources_arg(args.sources))
    (OUT / f"eval_{args.split}{tag}.json").write_text(json.dumps(m, indent=1), encoding="utf-8")


def cmd_export(args):
    """--name vocal_charter_2: only the weights, as an extra model of the ensemble (vocal_charter.json
    lists it in "ensemble"); the main one also writes the metadata."""
    import torch
    name = getattr(args, "name", "vocal_charter") or "vocal_charter"
    sd = torch.load(OUT / "model.pt", map_location="cpu")
    torch.save({k: v.half() for k, v in sd.items()}, MODELS / f"{name}.pt")
    n = np.load(OUT / "norm.npz")
    np.savez(MODELS / f"{name}_norm.npz", mean=n["mean"].astype(np.float32), std=n["std"].astype(np.float32))
    if name != "vocal_charter":
        print("exported", MODELS / f"{name}.pt", flush=True)
        return
    th = json.loads((OUT / "thresholds.json").read_text(encoding="utf-8"))
    test = json.loads((OUT / "eval_test.json").read_text(encoding="utf-8")) if (OUT / "eval_test.json").exists() else {}
    meta = {"arch": ARCH, "thresholds": th, "frame_s": vc.FRAME_S,
            "test": {k: round(v, 4) for k, v in test.items() if isinstance(v, float)}}
    (MODELS / "vocal_charter.json").write_text(json.dumps(meta, indent=1), encoding="utf-8")
    print("exported", MODELS / "vocal_charter.pt", flush=True)


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    t = sub.add_parser("train")
    t.add_argument("--epochs", type=int, default=30)
    t.add_argument("--bs", type=int, default=48)
    t.add_argument("--lr", type=float, default=4e-4)
    t.add_argument("--patience", type=int, default=5)
    t.add_argument("--arch", default="", help="width,layers (default 256,6)")
    t.add_argument("--sources", default="stem", help="stem, dmx, mixo or a list: stem,dmx,mixo (dmx: the voice separated from the mix; mixo: songs with only the mix)")
    e = sub.add_parser("eval")
    e.add_argument("--split", default="val")
    e.add_argument("--sources", default="stem")
    x = sub.add_parser("export")
    x.add_argument("--name", default="vocal_charter")
    for sp in (t, e, x):
        sp.add_argument("--syllables", action="store_true", help="the model also gets the lyrics' syllables (→ _work/vocal/syl)")
        sp.add_argument("--run", default="", help="another training's folder: _work/vocal/<run> (keeps the others)")
    args = ap.parse_args()
    global OUT, SYL
    if args.syllables:
        SYL, OUT = True, VW / "syl"
    if args.run:
        OUT = OUT / args.run
    OUT.mkdir(parents=True, exist_ok=True)
    set_arch(getattr(args, "arch", ""))
    {"train": cmd_train, "eval": cmd_eval, "export": cmd_export}[args.cmd](args)


if __name__ == "__main__":
    main()
