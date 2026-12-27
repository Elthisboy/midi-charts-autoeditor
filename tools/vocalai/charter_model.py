"""
The own charter model (tools/train/charter.py): from what the song sounds like to the Expert chart of
drums, bass, guitar or keys, trained on ~2 300 official charts of the user's library.

At every place a note can go (12 per beat of the chart's tempo map) it reads MERT-v1-95M on the mix
(reduced with the PCA it was trained with), the mix log-mel and each stem's energy and onset strength,
and says which chord sits there. On the bench (mix + Demucs stems, official tempo map) it places notes
closer to the official charts than STRUM (drums F1 0.69 → 0.95), our bass (0.77 → 0.87) and Fretformer
(guitar 0.65 → 0.70); its colours are best taken from a pitch (bass) or from Fretformer (guitar).

Everything here must compute exactly what tools/train/features.py and charter.py computed in training.
Files: models/charter.pt (weights, fp16), charter_norm.npz (PCA + scaling), charter.json (thresholds).
MERT (m-a-p/MERT-v1-95M, CC BY-NC 4.0, pinned revision) is downloaded on first use (≈ 380 MB).
"""
from __future__ import annotations

import json
import math
import os
from pathlib import Path

import numpy as np

import verify

HERE = Path(__file__).resolve().parent
MODELS = HERE / "models"
WEIGHTS, NORM, META = MODELS / "charter.pt", MODELS / "charter_norm.npz", MODELS / "charter.json"

SR = 24000
PER_BEAT = 12
HOP = 240
N_MELS = 64
STEMS = ("drums", "bass", "guitar", "keys", "vocals", "other")
PARTS = ("guitar", "bass", "drums", "keys")
MERT_ID = "m-a-p/MERT-v1-95M"
MERT_REV = "12af15fef9d0ac838c3f475bfbbf26d2060dd4f5"
MERT_LAYERS = range(4, 10)
PCA_DIM, NSTEM = 256, 6
DIN = PCA_DIM + N_MELS + NSTEM * 2
NSHAPE = 32
WIN = 384


def available() -> str | None:
    """Why the model cannot run here (None = it can)."""
    for p in (WEIGHTS, NORM, META):
        if not p.exists():
            return f"falta {p.name}"
    try:
        import transformers  # noqa: F401
    except Exception:                                      # noqa: BLE001
        return "falta la librería transformers en el entorno de IA"
    return None


# ── audio and the grid ────────────────────────────────────────────────────

def load_audio(path: Path) -> np.ndarray:
    """Mono float32 at SR (like features.load)."""
    import soundfile as sf
    import soxr
    try:
        y, sr = sf.read(str(path), dtype="float32", always_2d=True)
    except Exception:                                      # noqa: BLE001
        import librosa
        y, sr = librosa.load(str(path), sr=None, mono=False)
        y = np.atleast_2d(y).T.astype(np.float32)
    y = y.mean(axis=1)
    return soxr.resample(y, sr, SR).astype(np.float32) if sr != SR else y


def grid(beat_of, ms_of, sigs, dur_ms: float) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """ms (N,), position in the beat (N,) in twelfths and beat in the bar (N,) of every grid position
    from the start of the song to the end of the audio. sigs: [(quarter, quarters per bar)]."""
    end_b = beat_of(dur_ms)
    k = np.arange(0, int(math.ceil(end_b * PER_BEAT - 1e-9)))
    beats = k / PER_BEAT
    ms = np.array([ms_of(b) for b in beats], np.float64)
    frac = (k % PER_BEAT).astype(np.int64)
    sigs = sorted(sigs) or [(0.0, 4.0)]
    starts = [s for s, _ in sigs]
    bib = np.zeros(len(k), np.int64)
    import bisect
    for i, b in enumerate(beats):
        j = max(0, bisect.bisect_right(starts, b + 1e-6) - 1)
        s, qpb = sigs[j]
        bar = s + math.floor((b - s) / qpb + 1e-6) * qpb
        bib[i] = int(min(7, max(0, math.floor(b - bar + 1e-6))))
    return ms, frac, bib


def grid_features(ms: np.ndarray, stems: dict[str, np.ndarray], mix: np.ndarray):
    """mel (N, 64), per-stem energy + onset strength (N, 6, 2) and which stems exist (features.analyse)."""
    import librosa
    cell = np.diff(ms, append=ms[-1] + (ms[-1] - ms[-2] if len(ms) > 1 else 50))
    lo_f = np.clip(((ms - cell / 2) / 1000 * SR / HOP).astype(int), 0, None)
    hi_f = np.maximum(lo_f + 1, ((ms + cell / 2) / 1000 * SR / HOP).astype(int))

    def pool(frames: np.ndarray, how: str) -> np.ndarray:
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
    st = np.zeros((len(ms), NSTEM, 2), np.float32)
    mask = np.zeros(NSTEM, bool)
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
    return pool(mel, "mean").astype(np.float16), st.astype(np.float16), mask


class Mert:
    """MERT-v1-95M, mean of encoder layers 4-9 (features.Mert). Looked for in the editor's Hugging Face
    cache, then in the user's default one, downloaded otherwise."""

    def __init__(self, dev: str):
        import torch
        from transformers import AutoModel
        from transformers.utils import logging
        logging.set_verbosity_error()
        os.environ.setdefault("HF_HUB_DISABLE_SYMLINKS_WARNING", "1")
        self.torch, self.dev = torch, dev
        m = None
        default_cache = Path.home() / ".cache" / "huggingface" / "hub"
        for kw in ({"local_files_only": True}, {"local_files_only": True, "cache_dir": str(default_cache)}):
            try:
                m = AutoModel.from_pretrained(MERT_ID, trust_remote_code=True, revision=MERT_REV, **kw)
                break
            except Exception:                              # noqa: BLE001 — next place / download
                pass
        if m is None:
            m = AutoModel.from_pretrained(verify.hf_snapshot(MERT_ID), trust_remote_code=True)
        self.m = m.eval().to(dev)
        if dev == "cuda":
            self.m = self.m.half()
        self.outs: list = []
        for i in MERT_LAYERS:
            self.m.encoder.layers[i - 1].register_forward_hook(
                lambda mod, inp, out: self.outs.append(out[0] if isinstance(out, tuple) else out))

    def frames(self, y: np.ndarray, chunk_s: float = 20.0, margin_s: float = 2.5) -> np.ndarray:
        torch = self.torch
        hop = 320
        T = (len(y) - 400) // hop + 1
        out = np.zeros((max(T, 1), 768), np.float32)
        step, mg = int(chunk_s * SR), int(margin_s * SR)
        for s in range(0, len(y), step):
            a, b = max(0, s - mg), min(len(y), s + step + mg)
            seg = y[a:b]
            if len(seg) < 800:
                continue
            seg = (seg - seg.mean()) / (seg.std() + 1e-7)
            x = torch.from_numpy(seg)[None].to(self.dev)
            if self.dev == "cuda":
                x = x.half()
            self.outs.clear()
            with torch.no_grad():
                self.m(x)
            h = torch.stack(self.outs).float().mean(0)[0].cpu().numpy()
            f0, lo = a // hop, (s - a) // hop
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

    def free(self):
        del self.m
        if self.dev == "cuda":
            self.torch.cuda.empty_cache()


# ── the network (charter.make_model) ──────────────────────────────────────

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
            layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=0.1, batch_first=True, norm_first=True)
            self.enc = nn.TransformerEncoder(layer, layers, enable_nested_tensor=False)
            self.norm = nn.LayerNorm(d)
            self.shape = nn.Linear(d, NSHAPE)
            self.aux = nn.Linear(d, 4)

        def forward(self, x, frac, bib, part):
            L = x.shape[1]
            h = self.inp(x) + self.frac(frac) + self.bib(bib) + self.part(part)[:, None, :] + self.pos[:L]
            h = self.norm(self.enc(h))
            return self.shape(h), self.aux(h)

    return Charter()


def normalise(f: np.ndarray, mask: np.ndarray, nz) -> np.ndarray:
    f = f.astype(np.float32, copy=True)
    f[:, :PCA_DIM] /= nz["mert_sd"]
    f[:, PCA_DIM:] = (f[:, PCA_DIM:] - nz["rest_mu"]) / nz["rest_sd"]
    st = f[:, PCA_DIM + N_MELS:].reshape(len(f), NSTEM, 2)
    st[:, mask == 0, :] = 0
    f[:, PCA_DIM + N_MELS:] = st.reshape(len(f), -1)
    return np.concatenate([f, np.repeat(mask[None].astype(np.float32), len(f), 0)], axis=1)


def predict(model, x, frac, bib, part: int, dev: str):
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
            with torch.autocast(dev if dev == "cuda" else "cpu", dtype=torch.bfloat16, enabled=dev == "cuda"):
                sh, au = model(t(x, torch.float32), t(frac, torch.long), t(bib, torch.long), torch.tensor([part], device=dev))
            sh = torch.softmax(sh.float(), -1)[0].cpu().numpy()
            au = torch.sigmoid(au.float())[0].cpu().numpy()
            lo, hi = s - a, min(s + step, n) - a
            P[a + lo:a + hi] = sh[lo:hi]
            A[a + lo:a + hi] = au[lo:hi]
    return P, A


def decode(P: np.ndarray, thr: float) -> np.ndarray:
    note = 1 - P[:, 0]
    best = P[:, 1:].argmax(1) + 1
    out = np.where(note >= thr, best, 0)
    keep = out.copy()
    for i in np.nonzero(out)[0]:
        for j in (i - 1, i + 1):
            if 0 <= j < len(out) and out[j] and note[j] > note[i]:
                keep[i] = 0
    return keep


def to_rows(chords: np.ndarray, A: np.ndarray, ms: np.ndarray, part: str) -> list[dict]:
    """Chord per grid position → chartai rows {t, len, lane, vel, hopo, tom}."""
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
                rows.append({"t": round(float(ms[i]), 1), "len": round(float(ln), 1), "lane": lane, "vel": 100,
                             "hopo": False, "tom": bool(tom)})
    return rows


def run(mix_path: Path, stem_paths: dict[str, Path], beat_of, ms_of, sigs, parts, dev: str, progress=None,
        raw: dict | None = None) -> dict[str, list[dict]]:
    """Expert rows per part from the song's mix and whatever stems there are (slot → file). raw, when given,
    is filled with what the model believed: {"ms": grid, part: (P, A, threshold)} (rhythm_fusion reads it)."""
    import torch
    say = progress or (lambda *a, **k: None)
    meta = json.loads(META.read_text(encoding="utf-8"))
    nz = dict(np.load(NORM))
    mix = load_audio(mix_path)
    stems = {k: load_audio(p) for k, p in stem_paths.items() if p and Path(p).exists()}
    ms, frac, bib = grid(beat_of, ms_of, sigs, len(mix) / SR * 1000.0)
    say("charter", 10, f"Modelo propio: {len(ms)} posiciones de la rejilla, pistas: {', '.join(sorted(stems)) or 'solo la mezcla'}")
    mel, st, mask = grid_features(ms, stems, mix)
    say("charter", 25, "Modelo propio: escuchando la canción con MERT…")
    mert = Mert(dev)
    m = (mert.at(mix, ms).astype(np.float32) - nz["pca_mean"]) @ nz["pca_comps"].T
    mert.free()
    n = len(ms)
    f = np.concatenate([m, mel.astype(np.float32), st.astype(np.float32).reshape(n, -1)], axis=1)
    x = normalise(f, mask.astype(np.float32), nz)
    model = make_model().to(dev)
    sd = torch.load(WEIGHTS, map_location=dev)
    model.load_state_dict({k: v.float() for k, v in sd.items()})
    model.eval()
    out = {}
    for i, part in enumerate(parts):
        P, A = predict(model, x, frac, bib, PARTS.index(part), dev)
        out[part] = to_rows(decode(P, float(meta["thresholds"][part])), A, ms, part)
        if raw is not None:
            raw["ms"] = ms
            raw[part] = (P, A, float(meta["thresholds"][part]))
        say("charter", 60 + 35 * (i + 1) // len(parts), f"Modelo propio: {part} {len(out[part])} notas en Expert")
    del model
    if dev == "cuda":
        torch.cuda.empty_cache()
    return out
