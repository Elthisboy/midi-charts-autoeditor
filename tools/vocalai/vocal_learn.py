"""
Learning from the user's corrections. When the generator writes the vocals of a song (vocalai.json in the
song's data folder) and the user then fixes them in the editor and saves, the saved PART VOCALS is a
better answer than the model's for that voice. This module finds those songs, keeps only the phrases the
user touched (an untouched phrase may simply not have been reviewed) and fine-tunes a copy of the vocal
model on them. The copy joins the ensemble (vocal_charter.load) only when it does better than the
installed models on corrected songs it did not learn from.

    python vocalai.py learn --status          what there is to learn from
    python vocalai.py learn                   learn (needs MIN_SONGS corrected songs)
    python vocalai.py learn --reset           forget what was learned

Everything lives in <ai>/user_models (vocal_charter.user_dir()): the program's own models are never touched.
"""
from __future__ import annotations

import json
import os
import time
from pathlib import Path

import numpy as np

import vocal_charter as vc

MIN_SONGS = 3            # corrected songs needed (one or more of them are kept apart to check)
MIN_NOTES = 20           # corrected notes needed in a song for it to count
MATCH_S = 0.015          # a saved note within 15 ms of a generated one (start and end, same pitch) is the model's
USER_NAME = "vocal_charter_user"
LR = 3e-5
BASE = ("vocal_charter_2", "vocal_charter")    # the model the user's copy starts from (first that exists)
VOCAL_STEMS = ("vocals.ogg", "vocals_1.ogg", "vocals.opus", "vocals.wav", "vocals.mp3", "vocals.flac")


def default_roots() -> list[Path]:
    appdata = os.environ.get("APPDATA")
    return [Path(appdata) / n / "canciones" for n in ("MidiLyricEditor", "MidiChartsAutoEditor")] if appdata else []


# ── finding the corrected songs ───────────────────────────────────────────────

def _offset(saved: list, gen: list) -> float:
    """The shift (s) between the saved chart and the generated notes, in case the chart was moved after
    generating (re-sync, song.ini delay): the most common start difference, 0 when there is none."""
    if not saved or not gen:
        return 0.0
    gs = np.array(sorted(g["start"] for g in gen))
    d = []
    for s, *_ in saved:
        i = int(np.searchsorted(gs, s))
        for j in (i - 1, i):
            if 0 <= j < len(gs) and abs(s - gs[j]) < 2.0:
                d.append(s - gs[j])
    if not d:
        return 0.0
    h, edges = np.histogram(d, bins=np.arange(-2.0, 2.0001, 0.01))
    k = int(h.argmax())
    if h[k] < 0.3 * len(saved):
        return 0.0
    return 0.0 if abs(edges[k] + 0.005) < 0.015 else float(edges[k] + 0.005)


def _audio_for(d: Path, gen: dict, folder: Path) -> Path | None:
    a = gen.get("audio")
    if a and Path(a).exists() and gen.get("source") != "separated":
        return Path(a)
    if gen.get("source") == "separated":
        p = d / "vocals.wav"
        return p if p.exists() else None
    for name in VOCAL_STEMS:
        if (folder / name).exists():
            return folder / name
    return None


def inspect(d: Path) -> dict | None:
    """One data folder → what the user changed in the generated lead vocals, or None (nothing generated)."""
    import bench
    gpath, txt = d / "vocalai.json", d / "cancion.txt"
    if not gpath.exists() or not txt.exists():
        return None
    folder = Path(txt.read_text(encoding="utf-8").strip())
    midi = folder / "notes.mid"
    info = {"dir": str(d), "song": folder.name, "folder": str(folder)}
    if not midi.exists():
        return {**info, "skip": "la canción ya no está"}
    try:
        gen = json.loads(gpath.read_text(encoding="utf-8"))
        chart = bench.read_chart(midi, "PART VOCALS")
    except Exception as e:  # noqa: BLE001
        return {**info, "skip": f"no se pudo leer ({type(e).__name__})"}
    if not chart or not chart[0]:
        return {**info, "skip": "sin PART VOCALS"}
    saved, phrases = chart
    lead = [g for g in gen.get("notes", []) if g.get("part", "lead") in ("lead", "both", "")]
    audio = _audio_for(d, gen, folder)
    if audio is None:
        return {**info, "skip": "no está la voz con la que se generó"}
    off = _offset(saved, lead)
    gs = sorted(lead, key=lambda g: g["start"])
    starts = np.array([g["start"] for g in gs]) if gs else np.zeros(0)
    changed = []
    for s, e, m, _t in saved:
        s0, e0 = s - off, e - off
        i = int(np.searchsorted(starts, s0 - MATCH_S))
        same = False
        while i < len(gs) and gs[i]["start"] <= s0 + MATCH_S:
            g = gs[i]
            if abs(g["end"] - e0) <= MATCH_S and int(g["midi"]) == int(m):
                same = True
                break
            i += 1
        changed.append(not same)
    # deleted generated notes count too: a phrase where the user removed notes was reviewed
    ss = np.array(sorted(s - off for s, *_ in saved)) if saved else np.zeros(0)
    removed = [g for g in gs if not len(ss) or np.min(np.abs(ss - g["start"])) > MATCH_S]
    n_changed = int(sum(changed))
    return {**info, "midi": str(midi), "audio": str(audio), "offset": round(off, 3), "notes": len(saved),
            "changed": n_changed, "removed": len(removed), "share": round(n_changed / max(1, len(saved)), 3),
            "mtime": midi.stat().st_mtime, "phrases": len(phrases),
            "usable": n_changed + len(removed) >= MIN_NOTES}


def collect(roots: list[Path]) -> list[dict]:
    out = []
    for root in roots:
        if not root.is_dir():
            continue
        for d in sorted(root.iterdir()):
            if d.is_dir():
                r = inspect(d)
                if r is not None:
                    out.append(r)
    return out


# ── the training data of one song ─────────────────────────────────────────────

def _touched_mask(saved: list, phrases: list, changed_t: list, n: int) -> np.ndarray:
    """Frames the user reviewed: the phrases with a changed or removed note (the whole phrase, so the
    model also learns where nothing is sung), or ±1 s around each change when the chart has no phrases."""
    m = np.zeros(n, bool)
    spans = phrases or []
    for t in changed_t:
        hit = [(a, b) for a, b in spans if a - 0.05 <= t <= b + 0.05]
        for a, b in hit or [(t - 1.0, t + 1.0)]:
            m[max(0, int(a / vc.FRAME_S) - 10):min(n, int(b / vc.FRAME_S) + 10)] = True
    return m


def song_data(r: dict, rmvpe, gen_notes: list) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """(features, pitch targets, onset targets, reviewed mask) on the audio's timeline. Features cached."""
    import bench
    d = Path(r["dir"])
    audio = Path(r["audio"])
    st = audio.stat()
    sig = f"{audio}|{st.st_size}|{int(st.st_mtime)}"
    cache = d / "learn_x.npz"
    x = None
    if cache.exists():
        z = np.load(cache, allow_pickle=False)
        if str(z["sig"]) == sig:
            x = z["x"]
    if x is None:
        x = vc.features(vc.load16(audio), rmvpe)
        np.savez(cache, x=x, sig=np.array(sig))
    n = len(x)
    saved, phrases = bench.read_chart(Path(r["midi"]), "PART VOCALS")
    off = r["offset"]
    saved = [(s - off, e - off, m, t) for s, e, m, t in saved]
    phrases = [(a - off, b - off) for a, b in phrases]
    pitch = np.zeros(n, np.int8)
    on = np.zeros(n, np.uint8)
    for s, e, m, text in saved:
        a, b = int(round(s / vc.FRAME_S)), int(round(e / vc.FRAME_S))
        a, b = max(0, a), min(n, max(b, a + 1))
        if a >= n or b <= 0:
            continue
        text = str(text).strip()
        talky = text.endswith("#") or text.endswith("^")
        if not talky and not (vc.LO <= m <= vc.HI):
            continue
        pitch[a:b] = vc.TALKY if talky else m - vc.LO + 1
        on[a] |= 1
        if not text.startswith("+"):
            on[a] |= 2
    # where the user changed something: changed saved notes and generated notes that are gone
    gs = sorted(gen_notes, key=lambda g: g["start"])
    starts = np.array([g["start"] for g in gs]) if gs else np.zeros(0)
    changed_t = []
    for s, e, m, _t in saved:
        i = int(np.searchsorted(starts, s - MATCH_S))
        same = False
        while i < len(gs) and gs[i]["start"] <= s + MATCH_S:
            if abs(gs[i]["end"] - e) <= MATCH_S and int(gs[i]["midi"]) == int(m):
                same = True
                break
            i += 1
        if not same:
            changed_t.append(s)
    ss = np.array(sorted(s for s, *_ in saved)) if saved else np.zeros(0)
    changed_t += [g["start"] for g in gs if not len(ss) or np.min(np.abs(ss - g["start"])) > MATCH_S]
    return x, pitch, on, _touched_mask(saved, phrases, changed_t, n)


# ── scoring (the reviewed phrases only) ───────────────────────────────────────

def _ref_notes(pt, on, mask):
    out, i, n = [], 0, len(pt)
    while i < n:
        if pt[i] == 0 or not mask[i]:
            i += 1
            continue
        j = i + 1
        while j < n and pt[j] == pt[i] and not (on[j] & 1):
            j += 1
        out.append((i, int(pt[i])))
        i = j
    return out


def note_f1(P, O, th, pt, on, mask) -> tuple[int, int, int]:
    """(hits, generated, charted) in the reviewed frames: onset within ±100 ms and the exact pitch."""
    notes = vc.decode(P, O, th.get("voiced", 0.5), th.get("onset", 0.5))
    est = []
    for x in notes:
        a = int(round(x["start"] / vc.FRAME_S))
        if 0 <= a < len(mask) and mask[a]:
            est.append((a, vc.TALKY if x.get("talky") else int(x["midi"]) - vc.LO + 1))
    ref = _ref_notes(pt, on, mask)
    used, hit = set(), 0
    for a, c in est:
        for k, (b, rc) in enumerate(ref):
            if k not in used and abs(a - b) <= 5 and rc == c:
                used.add(k)
                hit += 1
                break
    return hit, len(est), len(ref)


def f1(h, e, r) -> float:
    p, rc = h / max(1, e), h / max(1, r)
    return 2 * p * rc / max(1e-9, p + rc)


# ── fine-tuning ───────────────────────────────────────────────────────────────

def finetune(base_sd: dict, mean, std, songs: list, dev: str, steps: int, report=None):
    """A copy of the base model trained on the reviewed frames of these songs (low rate, few steps: it
    should learn the user's way, not forget the library's)."""
    import torch
    model = vc.make_model(**vc.arch_of(base_sd), in_dim=int(base_sd["inp.0.weight"].shape[1]))
    model.load_state_dict({k: v.float() for k, v in base_sd.items()})
    model.to(dev).train()
    W = vc.WINDOW
    rng = np.random.default_rng(7)
    # window starts that see reviewed frames, weighted by how many
    cands = []
    for si, (x, pt, on, m) in enumerate(songs):
        n = len(x)
        for a in range(0, max(1, n - W), 32):
            k = int(m[a:a + W].sum())
            if k > 25:
                cands.append((si, a, k))
    if not cands:
        return None
    w = np.array([c[2] for c in cands], np.float64)
    w /= w.sum()
    opt = torch.optim.AdamW(model.parameters(), lr=float(os.environ.get("MLE_LEARN_LR", LR)), weight_decay=0.01)
    ce = torch.nn.CrossEntropyLoss(ignore_index=-100, label_smoothing=0.05)
    bce = torch.nn.BCEWithLogitsLoss(reduction="none", pos_weight=torch.tensor([6.0, 6.0], device=dev))
    bs = 8
    use_amp = dev.startswith("cuda")
    for step in range(steps):
        idx = rng.choice(len(cands), size=bs, p=w)
        xs, ps, ts, ms = [], [], [], []
        for i in idx:
            si, a, _ = cands[i]
            x, pt, on, m = songs[si]
            a = int(min(max(0, a + rng.integers(-16, 17)), max(0, len(x) - W)))
            xx = x[a:a + W].astype(np.float32)
            pp = pt[a:a + W].astype(np.int64)
            oo = on[a:a + W]
            mm = m[a:a + W]
            if len(xx) < W:
                pad = W - len(xx)
                xx = np.pad(xx, ((0, pad), (0, 0)))
                pp = np.pad(pp, (0, pad))
                oo = np.pad(oo, (0, pad))
                mm = np.pad(mm, (0, pad))
            k = int(rng.integers(-2, 3)) if rng.random() < 0.5 else 0
            if k:
                sal = xx[:, :vc.N_SAL]
                xx[:, :vc.N_SAL] = np.roll(sal, k, axis=1)
                if k > 0:
                    xx[:, :k] = 0
                else:
                    xx[:, vc.N_SAL + k:vc.N_SAL] = 0
                sung = (pp >= 1) & (pp < vc.TALKY)
                q = pp + k
                q[~sung] = pp[~sung]
                q[sung & ((q < 1) | (q >= vc.TALKY))] = -100
                pp = q
            pp = np.where(mm, pp, -100)
            xs.append((xx - mean) / std)
            ps.append(pp)
            t = np.stack([(oo & 1) > 0, (oo & 2) > 0], -1).astype(np.float32)
            t = np.maximum(t, np.maximum(np.roll(t, 1, 0), np.roll(t, -1, 0)))
            ts.append(t)
            ms.append(mm.astype(np.float32))
        x = torch.from_numpy(np.stack(xs).astype(np.float32)).to(dev)
        p = torch.from_numpy(np.stack(ps)).to(dev)
        t = torch.from_numpy(np.stack(ts)).to(dev)
        mk = torch.from_numpy(np.stack(ms)).to(dev)[..., None]
        with torch.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
            lp, lo = model(x)
        loss = ce(lp.float().reshape(-1, vc.N_CLASS), p.reshape(-1))
        loss = loss + 0.5 * (bce(lo.float(), t) * mk).sum() / mk.sum().clamp(min=1) / 2
        opt.zero_grad(set_to_none=True)
        loss.backward()
        torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
        opt.step()
        if report and step % 20 == 0:
            report(step / steps)
    model.eval()
    return model


def _probs(nets_w, x, dev):
    """Weighted geometric mean of the nets' pitch probabilities, weighted mean of their onsets."""
    logp, O, tw = None, None, 0.0
    for model, mean, std, wt in nets_w:
        p, o = vc.predict(x, model, mean, std, dev)
        lp = np.log(np.maximum(p, 1e-8)) * wt
        logp = lp if logp is None else logp + lp
        O = o * wt if O is None else O + o * wt
        tw += wt
    P = np.exp(logp / tw)
    return P / P.sum(axis=1, keepdims=True), O / tw


def learn(roots: list[Path], dev: str, progress) -> dict:
    import torch
    rows = [r for r in collect(roots) if r.get("usable")]
    if len(rows) < MIN_SONGS:
        return {"ok": False, "songs": len(rows),
                "msg": f"Hacen falta al menos {MIN_SONGS} canciones con voces generadas y corregidas "
                       f"(con {MIN_NOTES} notas cambiadas o más); hay {len(rows)}."}
    base_name = next((b for b in BASE if (vc.MODEL_DIR / f"{b}.pt").exists()), None)
    if base_name is None:
        return {"ok": False, "songs": len(rows), "msg": "No está instalado el modelo de voz."}
    progress("learn", 2, f"{len(rows)} canciones corregidas: leyendo tus correcciones…")
    rmvpe = vc.load_rmvpe(dev)
    data = []
    for i, r in enumerate(rows):
        gen = json.loads((Path(r["dir"]) / "vocalai.json").read_text(encoding="utf-8"))
        lead = [g for g in gen.get("notes", []) if g.get("part", "lead") in ("lead", "both", "")]
        data.append(song_data(r, rmvpe, lead))
        progress("learn", 2 + 28 * (i + 1) / len(rows), f"Escuchando {r['song']}")
    del rmvpe
    base_sd = torch.load(str(vc.MODEL_DIR / f"{base_name}.pt"), map_location="cpu")
    norm = np.load(vc.MODEL_DIR / f"{base_name}_norm.npz")
    mean, std = norm["mean"].astype(np.float32), norm["std"].astype(np.float32)
    nets, meta = vc.load(dev, user=False)
    th = meta.get("thresholds", {})
    base_w = [n for n in nets if n[0].in_dim == vc.DIM]
    reviewed = int(sum(int(m.sum()) for *_, m in data))
    steps = int(np.clip(reviewed / 40, 150, 600) * float(os.environ.get("MLE_LEARN_STEPS", 1)))

    # 1) check: in turns (up to 4), learn without some songs and compare on them, so every song is judged
    #    by a model that never saw it
    order = sorted(range(len(rows)), key=lambda i: rows[i]["mtime"])
    folds = min(4, len(rows))
    groups = [order[f::folds] for f in range(folds)]
    weights = (1.0, len(base_w) / 2, float(len(base_w)))       # the user model as one more / half / as much as all
    before, after = {}, {}
    t0 = time.time()
    for fi, test in enumerate(groups):
        train = [i for i in order if i not in test]
        span = 60.0 / folds
        progress("learn", 32 + span * fi, f"Comprobando ({fi + 1} de {folds})…")
        m = finetune(base_sd, mean, std, [data[i] for i in train], dev, steps,
                     lambda f, fi=fi, span=span: progress("learn", 32 + span * (fi + f), f"Comprobando ({fi + 1} de {folds})…"))
        for i in test:
            x, pt, on, mk = data[i]
            P, O = _probs(base_w, x, dev)
            for kk, v in zip("ger", note_f1(P, O, th, pt, on, mk)):
                before[kk] = before.get(kk, 0) + v
            for wt in weights:
                P, O = _probs(base_w + [(m, mean, std, wt)], x, dev)
                a_ = after.setdefault(wt, {})
                for kk, v in zip("ger", note_f1(P, O, th, pt, on, mk)):
                    a_[kk] = a_.get(kk, 0) + v
        del m
    f_before = f1(before["g"], before["e"], before["r"])
    best_wt = max(weights, key=lambda wt: f1(after[wt]["g"], after[wt]["e"], after[wt]["r"]))
    f_after = f1(after[best_wt]["g"], after[best_wt]["e"], after[best_wt]["r"])
    test = order
    result = {"ok": True, "songs": len(rows), "test_songs": [rows[i]["song"] for i in test],
              "reviewed_s": round(reviewed * vc.FRAME_S), "before": round(f_before, 3), "after": round(f_after, 3),
              "weight": best_wt / (best_wt + len(base_w)), "base": base_name, "steps": steps, "check_s": round(time.time() - t0)}
    if f_after < f_before + 0.005:
        progress("learn", 100, "No mejora en las canciones de prueba: no se activa")
        return {**result, "enabled": False,
                "msg": f"Con tus correcciones no mejora en las canciones de prueba ({f_before:.0%} → {f_after:.0%}): no se activa."}

    # 2) learn from every song and install it
    progress("learn", 64, "Mejora: aprendiendo de todas tus correcciones…")
    m = finetune(base_sd, mean, std, data, dev, steps, lambda f: progress("learn", 64 + 32 * f, "Aprendiendo…"))
    out = vc.user_dir()
    out.mkdir(parents=True, exist_ok=True)
    torch.save({k: v.half() for k, v in m.state_dict().items()}, out / f"{USER_NAME}.pt")
    np.savez(out / f"{USER_NAME}_norm.npz", mean=mean, std=std)
    info = {**result, "enabled": True, "weight_raw": best_wt, "when": time.strftime("%Y-%m-%d %H:%M"),
            "songs_used": [r["song"] for r in rows],
            "msg": f"Aprendido de {len(rows)} canciones. En las de prueba: {f_before:.0%} → {f_after:.0%} de notas acertadas."}
    (out / f"{USER_NAME}.json").write_text(json.dumps(info, indent=1, ensure_ascii=False), encoding="utf-8")
    vc._cache.clear()
    progress("learn", 100, info["msg"])
    return info


def status(roots: list[Path]) -> dict:
    rows = collect(roots)
    f = vc.user_dir() / f"{USER_NAME}.json"
    cur = json.loads(f.read_text(encoding="utf-8")) if f.exists() else None
    return {"songs": [{k: r.get(k) for k in ("song", "notes", "changed", "removed", "share", "usable", "skip")} for r in rows],
            "usable": sum(1 for r in rows if r.get("usable")), "min_songs": MIN_SONGS, "current": cur}


def reset() -> bool:
    d = vc.user_dir()
    gone = False
    for f in (d / f"{USER_NAME}.pt", d / f"{USER_NAME}_norm.npz", d / f"{USER_NAME}.json"):
        if f.exists():
            f.unlink()
            gone = True
    vc._cache.clear()
    return gone
