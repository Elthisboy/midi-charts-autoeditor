"""
Own vocal model («charter» for the voice): trained on the official PART VOCALS of the user's library
against their vocal stems (tools/train/vocal_model.py). It hears a vocal stem and writes the melody the
way a charter does: the pitch of each note (vibrato and scoops ignored, the game's octave), where notes
start and which ones are a «+» glide of the same syllable.

Same output as SOME (vocal_some.transcribe): [{start, end, midi}] in seconds, so vocalai.py uses it in
the same place: the lyrics decide which syllable goes when, this model gives each syllable its pitch and
splits the long ones that change note.

    notes = transcribe(wav_path, device)
"""
from __future__ import annotations

import json
import os
from pathlib import Path

import numpy as np

SR = 16000
HOP = 320                    # 20 ms
FRAME_S = HOP / SR
N_MELS = 64
LO, HI = 36, 84
SAL_LO, SAL_HI = 34, 87
N_SAL = SAL_HI - SAL_LO + 1  # 54
TALKY = 50
N_CLASS = 51                 # 0 none, 1..49 MIDI 36..84, 50 spoken
DIM = N_SAL + 1 + N_MELS
WINDOW = 512                 # frames the model sees at once (10.24 s)
SYL_DIM = 3                  # the syllable model also gets where each syllable starts / lasts / ends

MODEL_DIR = Path(__file__).resolve().parent / "models"


# ── features (the training data is made with these same functions) ──────────

def semitone_salience(hidden: np.ndarray) -> np.ndarray:
    """RMVPE's 360 bins (20 cents, bin 0 ≈ MIDI 23.5) → max per semitone MIDI 34..87."""
    out = np.zeros((hidden.shape[0], N_SAL), np.float32)
    for k in range(N_SAL):
        c = (SAL_LO + k - 23.5) * 5.0
        a, b = int(np.floor(c - 2)), int(np.ceil(c + 2)) + 1
        out[:, k] = hidden[:, max(0, a):min(360, b)].max(axis=1)
    return out


def features(y: np.ndarray, rmvpe) -> np.ndarray:
    """(n, DIM) float16, one row every 20 ms, from mono float32 audio at 16 kHz."""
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


# ── syllables (the lyrics alignment tells the syllable model where each one is) ──

_BUMP = np.array([0.25, 0.6, 1.0, 0.6, 0.25], np.float32)


def syllable_frames(pairs, n: int) -> np.ndarray:
    """[(start frame, end frame)] → (n, SYL_DIM): a bump at each start, 1 inside, a bump at each end."""
    out = np.zeros((n, SYL_DIM), np.float32)
    for a, b in pairs:
        a, b = int(round(a)), int(round(b))
        if b <= a or a >= n or b <= 0:
            continue
        out[max(0, a):min(n, b), 1] = 1.0
        for col, c in ((0, a), (2, b)):
            lo, hi = c - 2, c + 3
            k0, k1 = max(0, -lo), len(_BUMP) - max(0, hi - n)
            if k1 > k0:
                seg = out[max(0, lo):min(n, hi), col]
                np.maximum(seg, _BUMP[k0:k1], out=seg)
    return out


def syllables_from_targets(pt: np.ndarray, on: np.ndarray) -> list[tuple[int, int]]:
    """The charted syllables of a song's frame targets: from each syllable start (onset bit 2) to the next
    one or to where the voice stops."""
    n = len(pt)
    starts = np.where((on & 2) > 0)[0]
    out = []
    for i, a in enumerate(starts):
        nxt = starts[i + 1] if i + 1 < len(starts) else n
        silent = np.where(pt[a:nxt] == 0)[0]
        b = a + int(silent[0]) if len(silent) else nxt
        if b > a:
            out.append((int(a), int(b)))
    return out


def syllables_of(notes: list[dict]) -> list[tuple[float, float]]:
    """The syllables (s) of the generator's aligned notes: a note with text, plus its «+» continuations."""
    out: list[list[float]] = []
    for x in sorted(notes, key=lambda z: z["start"]):
        t = str(x.get("text", "")).strip()
        if t.startswith("+") and out:
            out[-1][1] = max(out[-1][1], float(x["end"]))
        elif t:
            out.append([float(x["start"]), float(x["end"])])
    return [(a, b) for a, b in out]


def syllable_channels(sylls: list[tuple[float, float]], n: int) -> np.ndarray:
    return syllable_frames([(a / FRAME_S, b / FRAME_S) for a, b in sylls], n)


# ── the network ───────────────────────────────────────────────────────────────

def make_model(d: int = 256, layers: int = 6, heads: int = 4, in_dim: int = DIM):
    import torch
    from torch import nn

    class ResConv(nn.Module):
        def __init__(self, d, k=5):
            super().__init__()
            self.c = nn.Conv1d(d, d, k, padding=k // 2)
            self.n = nn.LayerNorm(d)

        def forward(self, x):                                  # (B, T, d)
            return x + torch.nn.functional.gelu(self.c(self.n(x).transpose(1, 2)).transpose(1, 2))

    class VocalNet(nn.Module):
        def __init__(self):
            super().__init__()
            self.in_dim = in_dim
            self.inp = nn.Sequential(nn.Linear(in_dim, d), nn.GELU(), nn.Linear(d, d))
            self.conv = nn.Sequential(*[ResConv(d) for _ in range(3)])
            layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=0.1, batch_first=True, norm_first=True)
            self.tr = nn.TransformerEncoder(layer, layers, enable_nested_tensor=False)
            self.out = nn.LayerNorm(d)
            self.pitch = nn.Linear(d, N_CLASS)
            self.on = nn.Linear(d, 2)

        def forward(self, x):
            h = self.out(self.tr(self.conv(self.inp(x))))
            return self.pitch(h), self.on(h)

    return VocalNet()


def available() -> bool:
    return (MODEL_DIR / "vocal_charter.pt").exists() and (MODEL_DIR / "vocal_charter.json").exists()


_cache: dict = {}


def arch_of(sd: dict) -> dict:
    """A model's size from its weights (the ensemble mixes sizes): width, transformer layers, 64 per head."""
    d = int(sd["inp.0.weight"].shape[0])
    layers = 1 + max(int(k.split(".")[2]) for k in sd if k.startswith("tr.layers."))
    return {"d": d, "layers": layers, "heads": max(1, d // 64)}


def members(meta: dict) -> list[str]:
    """The models of the ensemble: "vocal_charter" and meta["ensemble"], or the comma list in
    MLE_VOCAL_MODELS (to compare combinations on the bench without touching the installed ones)."""
    env = os.environ.get("MLE_VOCAL_MODELS", "").strip()
    return [x.strip() for x in env.split(",") if x.strip()] if env else ["vocal_charter"] + list(meta.get("ensemble", []))


def user_dir() -> Path:
    """Where the model learned from the user's corrections lives (vocal_learn.py): next to the AI
    environment, so updating the program does not erase it. MLE_USER_MODELS overrides it (tests)."""
    if os.environ.get("MLE_USER_MODELS"):
        return Path(os.environ["MLE_USER_MODELS"])
    import sys
    pre = Path(sys.prefix)
    root = pre.parent if pre.name == ".venv" else Path(os.environ.get("LOCALAPPDATA", str(Path.home()))) / "MidiLyricEditor" / "ai"
    return root / "user_models"


def user_model() -> tuple[Path, float] | None:
    """The user's model and its weight in the ensemble, when one was learned and is switched on (not on the
    bench: MLE_VOCAL_MODELS names the models there)."""
    if os.environ.get("MLE_VOCAL_MODELS", "").strip():
        return None
    d = user_dir()
    f, info = d / "vocal_charter_user.pt", d / "vocal_charter_user.json"
    if not f.exists() or not info.exists():
        return None
    try:
        meta = json.loads(info.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        return None
    return (f, float(meta.get("weight_raw", 1.0))) if meta.get("enabled") else None


def _load_net(pt: Path, norm: Path, dev: str):
    import torch
    sd = torch.load(str(pt), map_location="cpu")
    model = make_model(**arch_of(sd), in_dim=int(sd["inp.0.weight"].shape[1]))
    model.load_state_dict({k: v.float() for k, v in sd.items()})
    model.eval().to(dev)
    z = np.load(norm)
    return model, z["mean"].astype(np.float32), z["std"].astype(np.float32)


def load(dev: str, user: bool = True):
    """The model (and the extra ones of the ensemble, meta["ensemble"]: other trainings whose
    probabilities are combined with the first's, and the one learned from the user's corrections)
    → ([(model, mean, std, weight)], meta)."""
    key = (dev, user)
    if key in _cache:
        return _cache[key]
    meta = json.loads((MODEL_DIR / "vocal_charter.json").read_text(encoding="utf-8"))
    nets = []
    for name in members(meta):
        if (MODEL_DIR / f"{name}.pt").exists():
            nets.append((*_load_net(MODEL_DIR / f"{name}.pt", MODEL_DIR / f"{name}_norm.npz", dev), 1.0))
    um = user_model() if user else None
    if um is not None:
        try:
            nets.append((*_load_net(um[0], um[0].with_name("vocal_charter_user_norm.npz"), dev), um[1]))
        except Exception:  # noqa: BLE001  (a broken user model never stops the generator)
            pass
    _cache[key] = (nets, meta)
    return _cache[key]


def model_sig() -> str:
    """Changes when any model of the ensemble changes (for the caches)."""
    meta = json.loads((MODEL_DIR / "vocal_charter.json").read_text(encoding="utf-8")) if available() else {}
    files = [MODEL_DIR / f"{name}.pt" for name in members(meta)]
    um = user_model()
    if um is not None:
        files.append(um[0])
    parts = []
    for f in files:
        if f.exists():
            st = f.stat()
            parts.append(f"{f.stem}:{st.st_size}:{int(st.st_mtime)}")
    return ",".join(parts) + os.environ.get("MLE_VOCAL_TH", "")


def predict_ensemble(x: np.ndarray, nets, dev: str, sylls: list | None = None, each: list | None = None):
    """The weighted geometric mean of the models' pitch probabilities, the weighted mean of their onsets.
    each: gets the sung pitches of every model apart (octaves.py: where they disagree by an octave).
    A syllable model gets the syllables (s) next to the sound; without them it sits out."""
    if sylls is not None:
        syl = syllable_channels(sylls, len(x))
    use = [n for n in nets if n[0].in_dim == len(n[1]) and (n[0].in_dim == x.shape[1] or sylls is not None)]
    logp, O, tw = None, None, 0.0
    for model, mean, std, wt in use:
        xi = x if model.in_dim == x.shape[1] else np.concatenate([x.astype(np.float32), syl], axis=1)
        p, o = predict(xi, model, mean, std, dev)
        if each is not None:
            each.append(p[:, 1:TALKY])
        lp = np.log(np.maximum(p, 1e-8)) * wt
        logp = lp if logp is None else logp + lp
        O = o * wt if O is None else O + o * wt
        tw += wt
    P = np.exp(logp / tw)
    return P / P.sum(axis=1, keepdims=True), O / tw


def predict(x: np.ndarray, model, mean, std, dev: str):
    """Per-frame pitch probabilities (n, 51) and onset probabilities (n, 2), in overlapping windows."""
    import torch
    n = len(x)
    xn = ((x.astype(np.float32) - mean) / std).astype(np.float32)
    P = np.zeros((n, N_CLASS), np.float32)
    O = np.zeros((n, 2), np.float32)
    W = np.zeros((n, 1), np.float32)
    hop = WINDOW // 2
    taper = np.hanning(WINDOW + 2)[1:-1].astype(np.float32)[:, None] + 1e-3
    starts = list(range(0, max(1, n - WINDOW + 1), hop))
    if not starts or starts[-1] + WINDOW < n:
        starts.append(max(0, n - WINDOW))
    with torch.no_grad():
        for a in starts:
            seg = xn[a:a + WINDOW]
            m = len(seg)
            if m < WINDOW:
                seg = np.pad(seg, ((0, WINDOW - m), (0, 0)))
            lp, lo = model(torch.from_numpy(seg)[None].to(dev))
            p = torch.softmax(lp[0], -1).cpu().numpy()[:m]
            o = torch.sigmoid(lo[0]).cpu().numpy()[:m]
            t = taper[:m]
            P[a:a + m] += p * t
            O[a:a + m] += o * t
            W[a:a + m] += t
    return P / W, O / W


def decode(P: np.ndarray, O: np.ndarray, voiced_th: float = 0.5, onset_th: float = 0.5, min_frames: int = 3) -> list[dict]:
    """Frame probabilities → notes {start, end, midi} (s). A note ends where the voice stops, at an onset
    peak, or where the most likely pitch changes for good (≥ min_frames)."""
    n = len(P)
    voiced = (1.0 - P[:, 0]) >= voiced_th
    best = P[:, 1:TALKY].argmax(axis=1) + LO                 # most likely sung pitch per frame
    talky = P[:, TALKY] > P[:, 1:TALKY].sum(axis=1)
    on = O[:, 0]
    peak = np.zeros(n, bool)
    for i in range(1, n - 1):
        peak[i] = on[i] >= onset_th and on[i] >= on[i - 1] and on[i] > on[i + 1]
    notes = []
    i = 0
    while i < n:
        if not voiced[i]:
            i += 1
            continue
        j = i + 1
        while j < n and voiced[j] and not peak[j]:
            # a lasting change of pitch also ends the note
            if best[j] != best[j - 1] and j + min_frames <= n and np.all(best[j:j + min_frames] == best[j]) \
                    and abs(int(best[j]) - int(np.median(best[i:j]))) >= 1 and j - i >= min_frames:
                break
            j += 1
        if j - i >= 2:
            seg = P[i:j, 1:TALKY].sum(axis=0)
            midi = int(seg.argmax()) + LO
            notes.append({"start": round(i * FRAME_S, 3), "end": round(j * FRAME_S, 3), "midi": midi,
                          "talky": bool(talky[i:j].mean() > 0.5)})
        i = j
    return notes


def load16(path: Path) -> np.ndarray:
    import soundfile as sf
    import soxr
    y, sr = sf.read(str(path), dtype="float32", always_2d=True)
    y = y.mean(axis=1)
    y = soxr.resample(y, sr, SR).astype(np.float32) if sr != SR else y
    peak = float(np.abs(y).max()) or 1.0
    return (y / peak * 0.9).astype(np.float32)


def apply_hints(P: np.ndarray, hints: dict | None, use_range: bool = True) -> np.ndarray:
    """The user's key / range (hints.py) weigh the sung pitches; how sure the model is that someone sings
    stays the same (the sung classes are rescaled to their old total)."""
    if not hints:
        return P
    import hints as hn
    w = hn.pitch_weights(LO, TALKY - 1, hints, use_range)
    if np.all(w == 1):
        return P
    P = P.copy()
    sung = P[:, 1:TALKY]
    tot = sung.sum(axis=1, keepdims=True)
    new = sung * w
    P[:, 1:TALKY] = new * (tot / np.maximum(new.sum(axis=1, keepdims=True), 1e-9))
    return P


CUT_COST = 3.5            # what one more note inside a word has to win
CUT_ONSET = 2.0           # weight of the onsets heard (log odds)
CUT_FLOOR = 0.02          # a frame's pitch probability never counts for less
CUT_MIN = 3               # frames of the shortest note
CUT_EXTRA = 5             # notes a word may have over its syllables
CUT_MAX = 1200            # frames of the longest word looked at (24 s)


def best_cut(P: np.ndarray, O: np.ndarray, sylls: int) -> list[tuple[int, int, int]] | None:
    """
    The notes [(first frame, end frame, midi)] that explain these frames best: each note is worth the
    log-probability of its pitch while the voice sounds, each cut the onset heard there less CUT_COST.
    At least one note per syllable. None when they do not fit.
    """
    n, sylls = len(P), max(1, sylls)
    if n < CUT_MIN * sylls or n > CUT_MAX:
        return None
    sung = P[:, 1:TALKY]
    logp = np.log(np.maximum(sung / np.maximum(sung.sum(axis=1, keepdims=True), 1e-6), CUT_FLOOR)) * (1.0 - P[:, :1])
    acc = np.vstack([np.zeros(sung.shape[1]), np.cumsum(logp, axis=0)])
    worth = np.full((n + 1, n + 1), -1e9)
    for j in range(CUT_MIN, n + 1):
        worth[:j - CUT_MIN + 1, j] = (acc[j] - acc[:j - CUT_MIN + 1]).max(axis=1)
    on = np.clip(O[:, 0], 0.02, 0.98)
    start = CUT_ONSET * np.log(on / (1 - on)) - CUT_COST
    kmax = min(sylls + CUT_EXTRA, n // CUT_MIN)
    best = np.full((kmax + 1, n + 1), -1e9)
    back = np.zeros((kmax + 1, n + 1), int)
    best[1] = worth[0]
    for k in range(2, kmax + 1):
        x = (best[k - 1][:n] + start)[:, None] + worth[:n]
        back[k], best[k] = x.argmax(axis=0), x.max(axis=0)
    k = max(range(sylls, kmax + 1), key=lambda q: best[q, n])
    if best[k, n] < -1e8:
        return None
    cuts = [n]
    for q in range(k, 1, -1):
        cuts.append(int(back[q, cuts[-1]]))
    cuts.append(0)
    cuts.reverse()
    return [(a, b, int((acc[b] - acc[a]).argmax()) + LO) for a, b in zip(cuts, cuts[1:])]


def recut(notes: list[dict], P: np.ndarray, O: np.ndarray) -> list[dict]:
    """
    Every word sung again on the notes that explain best what was heard (best_cut), between the start and
    the end the word already has: no more slides nobody sings, and the pitch changes where the voice
    changes. The syllables keep their text on the note that starts nearest to them. Bench (8 songs, from
    the mix): onsets F1 0.808 → 0.826, notes 0.653 → 0.680, melody 0.768 → 0.784;
    10 songs never looked at while tuning: 0.676 → 0.707, 0.552 → 0.582, 0.745 → 0.761.
    """
    notes = sorted(notes, key=lambda x: x["start"])
    words: list[list[dict]] = []
    for x in notes:
        slide = str(x.get("text", "")).startswith("+")
        same = words and (x.get("line"), x.get("word")) == (words[-1][0].get("line"), words[-1][0].get("word"))
        if words and (slide or (same and x.get("word", -1) not in (None, -1))):
            words[-1].append(x)
        else:
            words.append([x])
    out: list[dict] = []
    for i, word in enumerate(words):
        a, b = float(word[0]["start"]), float(word[-1]["end"])
        if i + 1 < len(words):
            b = min(b, float(words[i + 1][0]["start"]))
        if len({(x.get("line"), x.get("word")) for x in word}) > 1:
            out.extend(word)                # a slide of another word: two singers at once, leave it
            continue
        sylls = [x for x in word if not str(x.get("text", "")).startswith("+")]
        i0, i1 = int(round(a / FRAME_S)), min(len(P), int(round(b / FRAME_S)))
        cut = best_cut(P[i0:i1], O[i0:i1], len(sylls)) if sylls and i1 > i0 else None
        if not cut:
            out.extend(word)
            continue
        starts = [a] + [(i0 + c[0]) * FRAME_S for c in cut[1:]]
        ends = starts[1:] + [b]
        # each syllable on the free note nearest to where it was, in order
        at, k = {0: 0}, 0
        for s in range(1, len(sylls)):
            last = len(cut) - (len(sylls) - s)
            k = min(range(k + 1, last + 1), key=lambda c: abs(starts[c] - float(sylls[s]["start"])))
            at[k] = s
        cur = sylls[0]
        for c, (s0, e0) in enumerate(zip(starts, ends)):
            if c in at:
                cur = sylls[at[c]]
            m = dict(cur)
            m["start"], m["end"], m["midi"] = round(s0, 3), round(e0, 3), cut[c][2]
            if c not in at:
                m["text"] = "+"
            out.append(m)
    return out


def transcribe(wav: Path, device: str, sylls: list | None = None, hints: dict | None = None,
               probs: list | None = None, each: list | None = None) -> list[dict]:
    """The melody of a vocal stem, note by note (same format as SOME). sylls: the aligned syllables (s),
    for the models that use them; hints: the user's key and range (hints.py); probs: gets [P, O], what
    recut needs; each: the pitches of every model apart."""
    nets, meta = load(device)
    th = meta.get("thresholds", {})
    if os.environ.get("MLE_VOCAL_TH"):                   # "voiced,onset" (bench)
        v, o = (float(z) for z in os.environ["MLE_VOCAL_TH"].split(","))
        th = {"voiced": v, "onset": o}
    x = features(load16(wav), load_rmvpe(device))
    P, O = predict_ensemble(x, nets, device, sylls, each)
    P = apply_hints(P, hints)
    if probs is not None:
        probs[:] = [P, O]
    return decode(P, O, th.get("voiced", 0.5), th.get("onset", 0.5))
