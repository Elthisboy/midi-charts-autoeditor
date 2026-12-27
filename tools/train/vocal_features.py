"""
Vocal model, data: for every song with an official PART VOCALS and its own vocal stem, one npz in
_work/vocal/feats/<id>.npz with one row every 20 ms:

    x     (n, 119) f16   RMVPE salience pooled per semitone (MIDI 34..87, 54) + its voicing (1)
                         + log-mel 64 of the input (16 kHz)
    pitch (n,) i1        0 none, 1..49 = MIDI 36..84, 50 = spoken («#» / «^» talkies)
    on    (n,) u1        bit 0: a note starts here; bit 1: a syllable starts (not a «+» continuation)

The input is the vocal stem with a little of the rest of the band mixed back in (0–30 %, random per
song; a third of the songs get none): what Demucs leaves in a separated voice, so the model does not
only work on clean studio stems. Songs with a song.ini delay are skipped (audio and chart would be out
of step), like features.py.

    python vocal_features.py [--threads 3] [--limit N]

With --source demucs the input is instead what the generator really gets when a song has no vocal stem:
the full mix (all the stems summed) separated by Demucs htdemucs_ft → _work/vocal/dmx/feats/<id>.npz
(index in _work/vocal/dmx/). With --source mixonly the same for the songs that have no vocal stem at
all (only the mix): more training songs → _work/vocal/mixo/. Only the vocals model of the bag runs: its weights are one-hot, so the
result is the same as the whole bag, four times faster.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import pickle
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "vocalai"))
from library import LIB, WORK, TempoMap  # noqa: E402

OUT = WORK / "vocal" / "feats"
SR = 16000
HOP = 320                    # 20 ms
N_MELS = 64
LO, HI = 36, 84              # target range (the game's)
SAL_LO, SAL_HI = 34, 87      # salience semitones kept (a little margin)
N_SAL = SAL_HI - SAL_LO + 1  # 54
TALKY = 50
DIM = N_SAL + 1 + N_MELS


def rows(stem: bool = True) -> list[dict]:
    """The songs with a charted PART VOCALS and no delay; stem=False: those without a vocal stem instead
    (only the mix: song.ogg, sometimes with a few instrument stems)."""
    man = json.loads((WORK / "manifest.json").read_text(encoding="utf-8"))
    return [r for r in man if "error" not in r and r.get("vocals", {}).get("PART VOCALS", 0) > 50
            and r["delay"] in ("", "0", "0.0") and r["audio"]
            and any(k.lower().startswith("vocals") for k in r["audio"]) == stem]


def read_vocals(mid_path: Path):
    """PART VOCALS as [(start ms, end ms, midi, lyric)]."""
    import mido
    mid = mido.MidiFile(str(mid_path), clip=True)
    tempos = []
    for i, tr in enumerate(mid.tracks):
        name = next((m.name for m in tr if m.type == "track_name"), "")
        if i == 0 or name in ("", "TEMPO TRACK"):
            t = 0
            for m in tr:
                t += m.time
                if m.type == "set_tempo":
                    tempos.append((t, int(m.tempo)))
    tempos = sorted(set(tempos)) or [(0, 500_000)]
    if tempos[0][0] != 0:
        tempos.insert(0, (0, tempos[0][1]))
    tm = TempoMap(mid.ticks_per_beat, tempos)
    for tr in mid.tracks:
        if next((m.name for m in tr if m.type == "track_name"), "") != "PART VOCALS":
            continue
        t, on, lyr, notes = 0, {}, {}, []
        for m in tr:
            t += m.time
            if m.type in ("lyrics", "text") and not m.text.startswith("["):
                lyr[t] = m.text.strip()
            elif m.type == "note_on" and m.velocity > 0:
                on[m.note] = t
            elif m.type in ("note_off", "note_on"):
                s = on.pop(m.note, None)
                if s is not None and LO <= m.note <= HI and t > s:
                    notes.append((s, t, m.note))
        out = []
        for s, e, n in sorted(notes):
            out.append((float(tm.ms(s)), float(tm.ms(e)), n, lyr.get(s, "")))
        return out
    return []


def targets(notes, n: int):
    pitch = np.zeros(n, np.int8)
    on = np.zeros(n, np.uint8)
    for s, e, midi, text in notes:
        a, b = int(round(s / 20.0)), int(round(e / 20.0))
        a, b = max(0, a), min(n, max(b, a + 1))
        if a >= n:
            continue
        talky = text.endswith("#") or text.endswith("^")
        pitch[a:b] = TALKY if talky else midi - LO + 1
        on[a] |= 1
        if not text.startswith("+"):
            on[a] |= 2
    return pitch, on


def load16(path: Path) -> np.ndarray:
    import soundfile as sf
    import soxr
    try:
        y, sr = sf.read(str(path), dtype="float32", always_2d=True)
    except Exception:                                    # noqa: BLE001
        import librosa
        y, sr = librosa.load(str(path), sr=None, mono=False)
        y = np.atleast_2d(y).T.astype(np.float32)
    y = y.mean(axis=1)
    return soxr.resample(y, sr, SR).astype(np.float32) if sr != SR else y


def mix(parts: list[np.ndarray]) -> np.ndarray | None:
    if not parts:
        return None
    n = max(len(p) for p in parts)
    return sum(np.pad(p, (0, n - len(p))) for p in parts)


def bleed_of(sid: str) -> float:
    h = int(hashlib.sha1(sid.encode()).hexdigest()[:8], 16)
    return 0.0 if h % 3 == 0 else 0.30 * ((h >> 4) % 1000) / 1000.0


# ── features (shared with the inference side: tools/vocalai/vocal_charter.py) ──

_MEL = None


def semitone_salience(hidden: np.ndarray) -> np.ndarray:
    """RMVPE's 360 bins (20 cents, bin 0 ≈ MIDI 23.5) → max per semitone MIDI 34..87."""
    out = np.zeros((hidden.shape[0], N_SAL), np.float32)
    for k in range(N_SAL):
        c = (SAL_LO + k - 23.5) * 5.0
        a, b = int(np.floor(c - 2)), int(np.ceil(c + 2)) + 1
        out[:, k] = hidden[:, max(0, a):min(360, b)].max(axis=1)
    return out


def features(y: np.ndarray, rmvpe) -> np.ndarray:
    """(n, DIM) every 20 ms."""
    import librosa
    import torch
    n = len(y) // HOP + 1
    hid = []
    step = 30 * SR
    with torch.no_grad():
        for a in range(0, max(1, len(y)), step):
            seg = torch.from_numpy(np.ascontiguousarray(y[a:a + step]))[None].to(rmvpe.device)
            mel = rmvpe.mel(seg, center=True)
            m = mel.shape[-1]
            mel = torch.nn.functional.pad(mel, (0, 32 * ((m - 1) // 32 + 1) - m))
            h = rmvpe.model(mel)[0, :m].float().cpu().numpy()
            keep = m if a + step >= len(y) else step // 160
            hid.append(h[:keep])
    h10 = np.concatenate(hid)                                 # 10 ms
    h10 = np.pad(h10, ((0, max(0, 2 * n - len(h10))), (0, 0)))[:2 * n]
    h20 = np.maximum(h10[0::2], h10[1::2])                    # 20 ms
    sal = semitone_salience(h20)
    voiced = h20.max(axis=1, keepdims=True)
    mel = librosa.feature.melspectrogram(y=y, sr=SR, n_fft=1024, hop_length=HOP, n_mels=N_MELS, fmin=60, fmax=7600)
    lm = np.log(mel + 1e-6).T[:n]
    lm = np.pad(lm, ((0, n - len(lm)), (0, 0)), constant_values=np.log(1e-6))
    return np.concatenate([sal, voiced, lm], axis=1).astype(np.float16)


def load_rmvpe(dev: str):
    from rmvpe import RmvpePitch, ensure_weights
    ai = Path(os.environ.get("MLE_AI_DIR") or Path(os.environ.get("LOCALAPPDATA", "")) / "MidiLyricEditor" / "ai")
    return RmvpePitch(ensure_weights(Path(os.environ.get("MLE_RMVPE_DIR") or (ai / "rmvpe"))), dev)


BLEED_STEMS = 3              # how many of the other stems are mixed back in (decoding all 8 is the bottleneck)


def decode(r: dict):
    """The input audio (vocal stem + bleed) and the chart's notes; CPU and disk only, runs in a thread."""
    sid = r["id"]
    song = pickle.loads((WORK / "charts" / f"{sid}.pkl").read_bytes())
    folder = LIB / song["folder"]
    k = bleed_of(sid)
    names = sorted(song["audio"])
    vocal = [n for n in names if n.lower().startswith("vocals")]
    others = [n for n in names if not n.lower().startswith("vocals")]
    if k > 0 and others:
        h = int(hashlib.sha1(("stems" + sid).encode()).hexdigest()[:8], 16)
        others = [others[(h + i * 7) % len(others)] for i in range(min(BLEED_STEMS, len(others)))]
        others = sorted(set(others))
    else:
        others = []
    v = mix([load16(folder / song["audio"][n]) for n in vocal])
    b = mix([load16(folder / song["audio"][n]) for n in others])
    if b is not None:
        n = max(len(v), len(b))
        v = np.pad(v, (0, n - len(v))) + k * np.pad(b, (0, n - len(b)))
    peak = float(np.abs(v).max()) or 1.0
    v = (v / peak * 0.9).astype(np.float32)
    return v, read_vocals(folder / "notes.mid"), (k if others else 0.0)


def one(r: dict, rmvpe, decoded=None) -> dict:
    v, notes, k = decoded if decoded is not None else decode(r)
    x = features(v, rmvpe)
    pitch, on = targets(notes, len(x))
    np.savez(OUT / f"{r['id']}.npz", x=x, pitch=pitch, on=on)
    return {"id": r["id"], "split": r["split"], "frames": len(x), "notes": len(notes), "bleed": round(k, 3)}


# ── --source demucs: the separated voice of the full mix ──

DMX = WORK / "vocal" / "dmx"
MIXO = WORK / "vocal" / "mixo"   # --source mixonly: the songs that have no vocal stem at all (only the mix)
SR44 = 44100


def load44(path: Path) -> np.ndarray:
    """(2, n) float32 at 44.1 kHz."""
    import soundfile as sf
    import soxr
    try:
        y, sr = sf.read(str(path), dtype="float32", always_2d=True)
    except Exception:                                    # noqa: BLE001
        import librosa
        y, sr = librosa.load(str(path), sr=None, mono=False)
        y = np.atleast_2d(y).T.astype(np.float32)
    if y.shape[1] == 1:
        y = np.repeat(y, 2, axis=1)
    y = y[:, :2]
    if sr != SR44:
        y = soxr.resample(y, sr, SR44).astype(np.float32)
    return np.ascontiguousarray(y.T)


def decode_mix(r: dict):
    """The full mix (every stem summed) at 44.1 kHz stereo and the chart's notes; runs in a thread."""
    song = pickle.loads((WORK / "charts" / f"{r['id']}.pkl").read_bytes())
    folder = LIB / song["folder"]
    parts = [load44(folder / p) for p in song["audio"].values()]
    n = max(p.shape[1] for p in parts)
    m = sum(np.pad(p, ((0, 0), (0, n - p.shape[1]))) for p in parts)
    return m.astype(np.float32), read_vocals(folder / "notes.mid")


def load_vocal_model(dev: str):
    """The vocals model of htdemucs_ft alone (the bag's weights are one-hot: same output)."""
    from demucs.pretrained import get_model
    bag = get_model("htdemucs_ft")
    i = bag.sources.index("vocals")
    w = getattr(bag, "weights", None)
    assert w is not None and all((w[j][i] == 1.0) == (j == i) for j in range(len(w))), "htdemucs_ft is not one-hot any more"
    m = bag.models[i]
    m.to(dev).eval()
    return m, m.sources.index("vocals")


def separate_vocals(mix: np.ndarray, model, idx: int, dev: str) -> np.ndarray:
    """Like vocalai.separate (normalised by the mix, one shift), mono 16 kHz."""
    import soxr
    import torch
    from demucs.apply import apply_model
    wav = torch.from_numpy(mix)
    ref = wav.mean(0)
    mean, std = ref.mean(), ref.std() + 1e-8
    # half precision: 35 % faster, 0.2 % error against fp32 (measured)
    with torch.inference_mode(), torch.autocast("cuda", dtype=torch.float16, enabled=dev.startswith("cuda")):
        out = apply_model(model, ((wav - mean) / std)[None], device=dev, shifts=1, split=True, overlap=0.25, progress=False)[0, idx].float()
    v = (out * std + mean).mean(0).cpu().numpy().astype(np.float32)
    v = soxr.resample(v, SR44, SR).astype(np.float32)
    peak = float(np.abs(v).max()) or 1.0
    return (v / peak * 0.9).astype(np.float32)


def main_demucs(args, base: Path = DMX, stem: bool = True):
    feats = base / "feats"
    feats.mkdir(parents=True, exist_ok=True)
    todo = [r for i, r in enumerate(rows(stem)) if i % args.shards == args.shard]
    # the songs the stem pass kept, first the splits the bench and the early stop look at
    order = {"val": 0, "test": 1, "train": 2}
    todo.sort(key=lambda r: (order.get(r["split"], 3), r["id"]))
    if args.limit:
        todo = todo[:args.limit]
    done = set()
    for f in base.glob("index_*.jsonl"):
        done |= {json.loads(l)["id"] for l in f.read_text(encoding="utf-8").splitlines() if l.strip()}
    todo = [r for r in todo if r["id"] not in done]
    rmvpe = load_rmvpe(args.device)
    model, idx = load_vocal_model(args.device)
    log = base / f"index_{args.shard}.jsonl"
    t0 = time.time()
    from concurrent.futures import ThreadPoolExecutor
    pool = ThreadPoolExecutor(args.threads)
    ahead = args.threads + 1
    futs = {i: pool.submit(decode_mix, todo[i]) for i in range(min(ahead, len(todo)))}
    with log.open("a", encoding="utf-8") as f:
        for i, r in enumerate(todo):
            if i + ahead < len(todo):
                futs[i + ahead] = pool.submit(decode_mix, todo[i + ahead])
            try:
                mix, notes = futs.pop(i).result()
                v = separate_vocals(mix, model, idx, args.device)
                del mix
                x = features(v, rmvpe)
                pitch, on = targets(notes, len(x))
                np.savez(feats / f"{r['id']}.npz", x=x, pitch=pitch, on=on)
                info = {"id": r["id"], "split": r["split"], "frames": len(x), "notes": len(notes), "source": "demucs"}
            except Exception as e:                       # noqa: BLE001
                info = {"id": r["id"], "error": f"{type(e).__name__}: {e}"}
            f.write(json.dumps(info) + "\n")
            f.flush()
            if i % 20 == 0:
                el = time.time() - t0
                print(f"[dmx {args.shard}] {i + 1}/{len(todo)}  {el / 60:.1f} min  ({el / (i + 1):.1f} s/canción)", flush=True)
    print(f"[dmx {args.shard}] done {len(todo)} in {(time.time() - t0) / 60:.1f} min", flush=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--shard", type=int, default=0)
    ap.add_argument("--shards", type=int, default=1)
    ap.add_argument("--limit", type=int, default=0)
    ap.add_argument("--device", default="cuda")
    ap.add_argument("--threads", type=int, default=3)
    ap.add_argument("--source", choices=["stem", "demucs", "mixonly"], default="stem")
    args = ap.parse_args()
    if args.source == "demucs":
        return main_demucs(args)
    if args.source == "mixonly":
        return main_demucs(args, MIXO, stem=False)
    OUT.mkdir(parents=True, exist_ok=True)
    todo = [r for i, r in enumerate(rows()) if i % args.shards == args.shard]
    if args.limit:
        todo = todo[:args.limit]
    rmvpe = load_rmvpe(args.device)
    log = WORK / "vocal" / f"index_{args.shard}.jsonl"
    done = set()
    for f in (WORK / "vocal").glob("index_*.jsonl"):            # earlier runs, any shard count
        done |= {json.loads(l)["id"] for l in f.read_text(encoding="utf-8").splitlines() if l.strip()}
    todo = [r for r in todo if r["id"] not in done]
    t0 = time.time()
    from concurrent.futures import ThreadPoolExecutor
    pool = ThreadPoolExecutor(args.threads)                      # decode the next songs while the GPU works
    ahead = 2 * args.threads
    futs = {i: pool.submit(decode, todo[i]) for i in range(min(ahead, len(todo)))}
    with log.open("a", encoding="utf-8") as f:
        for i, r in enumerate(todo):
            if i + ahead < len(todo):
                futs[i + ahead] = pool.submit(decode, todo[i + ahead])
            try:
                info = one(r, rmvpe, futs.pop(i).result())
            except Exception as e:                       # noqa: BLE001
                info = {"id": r["id"], "error": f"{type(e).__name__}: {e}"}
            f.write(json.dumps(info) + "\n")
            f.flush()
            if i % 20 == 0:
                el = time.time() - t0
                print(f"[{args.shard}] {i + 1}/{len(todo)}  {el / 60:.1f} min", flush=True)
    print(f"[{args.shard}] done {len(todo)} in {(time.time() - t0) / 60:.1f} min", flush=True)


if __name__ == "__main__":
    main()
