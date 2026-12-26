"""
Step 2b — what the song sounds like at every place a note can go.

    python features.py [--limit N] [--split train|val|test] [--only ID …]

For every song of the manifest (delay 0 only: the 15 with a song.ini delay are skipped so audio and
chart line up for sure) the chart's own tempo map gives a grid of 12 positions per beat (16ths and
8th / 16th triplets all fall on it). At each position:

    mert   (N, 768) f16  MERT-v1-95M on the whole mix, mean of layers 4-9 (musical content)
    mel    (N, 64)  f16  log-mel of the mix, mean over the position's cell
    stems  (N, 6, 2) f16 per stem (drums, bass, guitar, keys, vocals, other): log energy (mean over the
                         cell) and onset strength (max over the cell); zeros where the song has no
                         such stem, see stem_mask
    ticks  (N,) f32, ms (N,) f32

→ _work/features/<id>.npz. Resumable (songs already done are skipped). Reads the library only.
MERT: m-a-p/MERT-v1-95M (CC BY-NC 4.0), pinned revision, in the Hugging Face cache of the user.
"""
from __future__ import annotations

import json
import os
import pickle
import sys
import time
import warnings
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

import numpy as np

from library import LIB, WORK, TempoMap

os.environ.setdefault("HF_HUB_DISABLE_SYMLINKS_WARNING", "1")
warnings.filterwarnings("ignore")

OUT = WORK / "features"
SR = 24000
PER_BEAT = 12
MERT_ID = "m-a-p/MERT-v1-95M"
MERT_REV = "12af15fef9d0ac838c3f475bfbbf26d2060dd4f5"
MERT_LAYERS = range(4, 10)               # 1-based encoder layers averaged
STEMS = ("drums", "bass", "guitar", "keys", "vocals", "other")
HOP = 240                                # 100 frames per second for mel / energy / onsets
N_MELS = 64


def stem_slot(name: str, names: set[str]) -> str | None:
    n = name.lower()
    if n.startswith("drums"):
        return "drums"
    if n == "bass":
        return "bass"
    if n == "rhythm":                     # Rock Band rips: rhythm.ogg is the bass, unless there is a bass.ogg
        return "guitar" if "bass" in names else "bass"
    if n == "guitar":
        return "guitar"
    if n == "keys":
        return "keys"
    if n.startswith("vocals"):
        return "vocals"
    if n == "song":
        return "other"
    return "other"


def load(path: Path) -> np.ndarray:
    """Mono float32 at SR."""
    import soundfile as sf
    import soxr
    try:
        y, sr = sf.read(str(path), dtype="float32", always_2d=True)
    except Exception:                                    # noqa: BLE001 — formats libsndfile cannot read
        import librosa
        y, sr = librosa.load(str(path), sr=None, mono=False)
        y = np.atleast_2d(y).T.astype(np.float32)
    y = y.mean(axis=1)
    return soxr.resample(y, sr, SR).astype(np.float32) if sr != SR else y


def cpu_part(sid: str) -> dict | None:
    """Decoding, the grid, mel and per-stem features (worker process)."""
    import librosa
    song = pickle.loads((WORK / "charts" / f"{sid}.pkl").read_bytes())
    folder = LIB / song["folder"]
    names = set(song["audio"])
    stems: dict[str, np.ndarray] = {}
    for name, file in song["audio"].items():
        slot = stem_slot(name, names)
        try:
            y = load(folder / file)
        except Exception as e:                           # noqa: BLE001
            return {"id": sid, "error": f"{file}: {type(e).__name__}: {e}"}
        cur = stems.get(slot)
        if cur is None:
            stems[slot] = y
        else:
            n = max(len(cur), len(y))
            stems[slot] = np.pad(cur, (0, n - len(cur))) + np.pad(y, (0, n - len(y)))
    if not stems:
        return {"id": sid, "error": "sin audio"}
    out = analyse(song, stems)
    out["id"] = sid
    return out


def analyse(song: dict, stems: dict[str, np.ndarray], mix: np.ndarray | None = None) -> dict:
    """Grid, mel and per-stem features of a song from its stems (slot → mono SR audio); the mix is
    their sum unless given (the bench passes the real mix next to Demucs stems)."""
    import librosa
    if mix is None:
        n = max(len(y) for y in stems.values())
        mix = np.zeros(n, np.float32)
        for y in stems.values():
            mix[:len(y)] += y
        peak = float(np.abs(mix).max()) or 1.0
        mix /= max(1.0, peak / 0.98)
    n = len(mix)

    tmap = TempoMap(song["tpb"], song["tempos"])
    dur_ms = n / SR * 1000.0
    end_tick = float(tmap.tick(dur_ms))
    step = song["tpb"] / PER_BEAT
    ticks = np.arange(0.0, end_tick, step)
    ms = tmap.ms(ticks)
    cell = np.diff(ms, append=ms[-1] + (ms[-1] - ms[-2] if len(ms) > 1 else 50))
    lo_f = np.clip(((ms - cell / 2) / 1000 * SR / HOP).astype(int), 0, None)
    hi_f = np.maximum(lo_f + 1, ((ms + cell / 2) / 1000 * SR / HOP).astype(int))

    def pool(frames: np.ndarray, how: str) -> np.ndarray:
        """(T, D) frames → (N, D) per grid cell."""
        T = len(frames)
        c = np.concatenate([np.zeros((1, frames.shape[1]), np.float64), np.cumsum(frames, axis=0)])
        a, b = np.clip(lo_f, 0, T - 1), np.clip(hi_f, 1, T)
        if how == "mean":
            return ((c[b] - c[a]) / np.maximum(1, b - a)[:, None]).astype(np.float32)
        out = np.empty((len(a), frames.shape[1]), np.float32)
        for i, (x, y) in enumerate(zip(a, b)):
            out[i] = frames[x:max(y, x + 1)].max(axis=0)
        return out

    mel = librosa.feature.melspectrogram(y=mix, sr=SR, n_fft=1024, hop_length=HOP, n_mels=N_MELS, fmax=11000)
    mel = np.log(mel + 1e-6).T
    st = np.zeros((len(ticks), len(STEMS), 2), np.float32)
    mask = np.zeros(len(STEMS), bool)
    for k, name in enumerate(STEMS):
        y = stems.get(name)
        if y is None or float(np.abs(y).max()) < 1e-4:
            continue
        mask[k] = True
        S = librosa.feature.melspectrogram(y=y, sr=SR, n_fft=1024, hop_length=HOP, n_mels=40)
        logS = np.log(S + 1e-6)
        energy = logS.mean(axis=0, keepdims=True).T
        flux = np.maximum(0, np.diff(logS, axis=1, prepend=logS[:, :1])).mean(axis=0, keepdims=True).T
        st[:, k, 0] = pool(energy, "mean")[:, 0]
        st[:, k, 1] = pool(flux, "max")[:, 0]
    return {"mix": mix, "ticks": ticks.astype(np.float32), "ms": ms.astype(np.float32),
            "mel": pool(mel, "mean").astype(np.float16), "stems": st.astype(np.float16), "stem_mask": mask}


class Mert:
    def __init__(self, dev: str):
        import torch
        from transformers import AutoModel
        from transformers.utils import logging
        logging.set_verbosity_error()
        self.torch = torch
        self.dev = dev
        self.m = AutoModel.from_pretrained(MERT_ID, trust_remote_code=True, revision=MERT_REV).eval().to(dev)
        if dev == "cuda":
            self.m = self.m.half()
        self.outs: list = []
        for i in MERT_LAYERS:
            self.m.encoder.layers[i - 1].register_forward_hook(
                lambda mod, inp, out: self.outs.append(out[0] if isinstance(out, tuple) else out))

    def frames(self, y: np.ndarray, chunk_s: float = 20.0, margin_s: float = 2.5) -> np.ndarray:
        """(T, 768) at 75 frames per second (frame i centred at (320 i + 200) / SR)."""
        torch = self.torch
        hop = 320
        T = (len(y) - 400) // hop + 1
        out = np.zeros((max(T, 1), 768), np.float32)
        step = int(chunk_s * SR)
        mg = int(margin_s * SR)
        for s in range(0, len(y), step):
            a, b = max(0, s - mg), min(len(y), s + step + mg)
            seg = y[a:b]
            if len(seg) < 800:
                continue
            seg = (seg - seg.mean()) / (seg.std() + 1e-7)     # what MERT's feature extractor does
            x = torch.from_numpy(seg)[None].to(self.dev)
            if self.dev == "cuda":
                x = x.half()
            self.outs.clear()
            with torch.no_grad():
                self.m(x)
            h = torch.stack(self.outs).float().mean(0)[0].cpu().numpy()
            f0 = a // hop
            lo = (s - a) // hop
            hi = min(len(h), lo + step // hop)
            n = min(hi - lo, T - (f0 + lo))
            if n > 0:
                out[f0 + lo:f0 + lo + n] = h[lo:lo + n]
        return out

    def at(self, y: np.ndarray, ms: np.ndarray) -> np.ndarray:
        fr = self.frames(y)
        pos = np.clip((ms / 1000.0 * SR - 200) / 320, 0, len(fr) - 1)
        i0 = np.floor(pos).astype(int)
        i1 = np.minimum(i0 + 1, len(fr) - 1)
        w = (pos - i0)[:, None].astype(np.float32)
        return (fr[i0] * (1 - w) + fr[i1] * w).astype(np.float16)


def main():
    argv = sys.argv[1:]
    limit = int(argv[argv.index("--limit") + 1]) if "--limit" in argv else None
    split = argv[argv.index("--split") + 1] if "--split" in argv else None
    only = set(argv[argv.index("--only") + 1:]) if "--only" in argv else None
    man = json.loads((WORK / "manifest.json").read_text(encoding="utf-8"))
    rows = [r for r in man if "error" not in r and r["audio"] and r["delay"] in ("", "0", "0.0")
            and (split is None or r["split"] == split) and (only is None or r["id"] in only)]
    # test and val first (they are what we measure on), then train
    rows.sort(key=lambda r: {"test": 0, "val": 1}.get(r["split"], 2))
    OUT.mkdir(parents=True, exist_ok=True)
    todo = [r["id"] for r in rows if not (OUT / f"{r['id']}.npz").exists()]
    if limit:
        todo = todo[:limit]
    print(f"{len(rows)} canciones con audio; faltan {len(todo)}", flush=True)
    if not todo:
        return
    import torch
    dev = "cuda" if torch.cuda.is_available() else "cpu"
    mert = Mert(dev)
    errors = []
    t0 = time.time()
    audio_s = 0.0
    with ProcessPoolExecutor(max_workers=6) as ex:
        futs = [ex.submit(cpu_part, sid) for sid in todo[:8]]
        nxt = 8
        for i in range(len(todo)):
            r = futs[i].result()
            if nxt < len(todo):
                futs.append(ex.submit(cpu_part, todo[nxt]))
                nxt += 1
            futs[i] = None
            if r is None or "error" in r:
                errors.append(r)
                print("  error", r, flush=True)
                continue
            try:
                mert_f = mert.at(r["mix"], r["ms"])
            except Exception as e:                       # noqa: BLE001 — e.g. out of memory on a 20-min live set
                errors.append({"id": r["id"], "error": f"MERT: {e}"})
                print("  error MERT", r["id"], e, flush=True)
                if dev == "cuda":
                    torch.cuda.empty_cache()
                continue
            audio_s += len(r["mix"]) / SR
            tmp = OUT / f"{r['id']}.tmp.npz"
            np.savez(tmp, mert=mert_f, mel=r["mel"], stems=r["stems"], stem_mask=r["stem_mask"],
                     ticks=r["ticks"], ms=r["ms"])
            tmp.replace(OUT / f"{r['id']}.npz")
            if (i + 1) % 20 == 0 or i + 1 == len(todo):
                el = time.time() - t0
                eta = el / (i + 1) * (len(todo) - i - 1)
                print(f"  {i + 1}/{len(todo)}  {audio_s / 3600:.1f} h de audio en {el / 60:.0f} min"
                      f"  (faltan ~{eta / 60:.0f} min)", flush=True)
    (WORK / "features_errors.json").write_text(json.dumps(errors, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"terminado: {len(todo) - len(errors)} canciones, {len(errors)} con error", flush=True)


if __name__ == "__main__":
    main()
