"""
Own harmony model: trained on the official HARM1 / HARM2 / HARM3 of the user's library against their
vocal stems (tools/train/harmony_model.py). It hears the whole vocal track (lead + backing voices) and,
knowing the melody (the lead notes), writes what the second and third voices sing, frame by frame, the
way the charts do: the pitch of each harmony note, or nothing where only the lead sings.

    h = harmonize(wav_path, lead_notes, device)       # lead_notes: [{start, end, midi, text}] (s)
    h["v2"], h["v3"]                                   # [{start, end, midi, text, lead}] ready for V2 / V3

The features are the vocal model's (vocal_charter.features: RMVPE salience, voicing, log-mel) plus a
log-CQT at a third of a semitone, so several voices at once can be seen.
"""
from __future__ import annotations

import json
from pathlib import Path

import numpy as np

import vocal_charter as vc

CQT_LO = 34
BPS = 3
N_CQT = 54 * BPS
LEAD_DIM = vc.N_SAL + 2                     # the melody as a one-hot on the salience axis + sung + spoken
DIM = vc.DIM + N_CQT + LEAD_DIM             # 119 + 162 + 56 = 337
WINDOW = vc.WINDOW
MODEL_DIR = vc.MODEL_DIR


def cqt(y: np.ndarray, n: int) -> np.ndarray:
    import librosa
    fmin = librosa.midi_to_hz(CQT_LO - 1.0 / BPS)
    c = np.abs(librosa.cqt(y, sr=vc.SR, hop_length=vc.HOP, fmin=fmin, n_bins=N_CQT, bins_per_octave=12 * BPS)).T
    c = np.log(c + 1e-4).astype(np.float32)[:n]
    return np.pad(c, ((0, n - len(c)), (0, 0)), constant_values=np.log(1e-4)).astype(np.float16)


def lead_onehot(cls: np.ndarray) -> np.ndarray:
    """Frame classes of the melody (0 none, 1..49 MIDI 36..84, 50 spoken) → (n, 56)."""
    n = len(cls)
    out = np.zeros((n, LEAD_DIM), np.float16)
    sung = (cls >= 1) & (cls < vc.TALKY)
    idx = np.where(sung)[0]
    out[idx, (cls[idx].astype(int) - 1 + vc.LO - vc.SAL_LO)] = 1
    out[:, vc.N_SAL] = (cls > 0)
    out[:, vc.N_SAL + 1] = (cls == vc.TALKY)
    return out


def lead_classes(notes: list[dict], n: int) -> np.ndarray:
    cls = np.zeros(n, np.int8)
    for x in notes:
        a, b = int(round(x["start"] / vc.FRAME_S)), int(round(x["end"] / vc.FRAME_S))
        a, b = max(0, a), min(n, max(b, a + 1))
        if a >= n:
            continue
        t = str(x.get("text", ""))
        m = int(round(float(x.get("midi") or 0)))
        if t.endswith("#") or t.endswith("^") or x.get("talky"):
            cls[a:b] = vc.TALKY
        elif vc.LO <= m <= vc.HI:
            cls[a:b] = m - vc.LO + 1
    return cls


# ── the network ───────────────────────────────────────────────────────────────

def make_model(d: int = 256, layers: int = 6, heads: int = 4):
    import torch
    from torch import nn

    class ResConv(nn.Module):
        def __init__(self, d, k=5):
            super().__init__()
            self.c = nn.Conv1d(d, d, k, padding=k // 2)
            self.n = nn.LayerNorm(d)

        def forward(self, x):
            return x + torch.nn.functional.gelu(self.c(self.n(x).transpose(1, 2)).transpose(1, 2))

    class HarmNet(nn.Module):
        def __init__(self):
            super().__init__()
            self.inp = nn.Sequential(nn.Linear(DIM, d), nn.GELU(), nn.Linear(d, d))
            self.conv = nn.Sequential(*[ResConv(d) for _ in range(3)])
            layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=0.1, batch_first=True, norm_first=True)
            self.tr = nn.TransformerEncoder(layer, layers, enable_nested_tensor=False)
            self.out = nn.LayerNorm(d)
            self.h2 = nn.Linear(d, vc.N_CLASS)
            self.h3 = nn.Linear(d, vc.N_CLASS)
            self.on = nn.Linear(d, 2)

        def forward(self, x):
            h = self.out(self.tr(self.conv(self.inp(x))))
            return self.h2(h), self.h3(h), self.on(h)

    return HarmNet()


def available() -> bool:
    return (MODEL_DIR / "harmony_charter.pt").exists() and (MODEL_DIR / "harmony_charter.json").exists()


_cache: dict = {}


def load(dev: str):
    import torch
    if dev in _cache:
        return _cache[dev]
    meta = json.loads((MODEL_DIR / "harmony_charter.json").read_text(encoding="utf-8"))
    model = make_model(**meta.get("arch", {}))
    sd = torch.load(str(MODEL_DIR / "harmony_charter.pt"), map_location="cpu")
    model.load_state_dict({k: v.float() for k, v in sd.items()})
    model.eval().to(dev)
    norm = np.load(MODEL_DIR / "harmony_charter_norm.npz")
    _cache[dev] = (model, norm["mean"].astype(np.float32), norm["std"].astype(np.float32), meta)
    return _cache[dev]


def predict(x: np.ndarray, model, mean, std, dev: str):
    """(n, DIM) → per-frame probabilities of V2 (n, 51), V3 (n, 51) and their onsets (n, 2)."""
    import torch
    n = len(x)
    xn = ((x.astype(np.float32) - mean) / std).astype(np.float32)
    P2 = np.zeros((n, vc.N_CLASS), np.float32)
    P3 = np.zeros((n, vc.N_CLASS), np.float32)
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
            l2, l3, lo = model(torch.from_numpy(seg)[None].to(dev))
            t = taper[:m]
            P2[a:a + m] += torch.softmax(l2[0].float(), -1).cpu().numpy()[:m] * t
            P3[a:a + m] += torch.softmax(l3[0].float(), -1).cpu().numpy()[:m] * t
            O[a:a + m] += torch.sigmoid(lo[0].float()).cpu().numpy()[:m] * t
            W[a:a + m] += t
    return P2 / W, P3 / W, O / W


def on_syllables(P: np.ndarray, lead: list[dict], present_th: float = 0.5, hints: dict | None = None,
                 direction: str | None = None) -> list[dict]:
    """A harmony note on each lead note where the voice is there (mean P(sung) ≥ present_th) with the most
    likely pitch over the note — the way the charts write harmonies: the lead's syllables, other notes.
    hints: the key weighs the pitches; direction («up» / «down»): the side of the melody it sings on."""
    import hints as hn
    key_w = hn.pitch_weights(vc.LO, vc.TALKY - 1, hints, use_range=False)
    out = []
    n = len(P)
    for x in lead:
        a, b = int(round(x["start"] / vc.FRAME_S)), int(round(x["end"] / vc.FRAME_S))
        a, b = max(0, a), min(n, max(b, a + 1))
        if a >= n:
            continue
        seg = P[a:b]
        if float((1.0 - seg[:, 0]).mean()) < present_th:
            continue
        talky = float(seg[:, vc.TALKY].mean()) > float(seg[:, 1:vc.TALKY].sum(axis=1).mean())
        lead_m = int(round(float(x.get("midi") or 0)))
        w = key_w * hn.side_weights(vc.LO, vc.TALKY - 1, lead_m, direction)
        midi = int((seg[:, 1:vc.TALKY].sum(axis=0) * w).argmax()) + vc.LO
        out.append({"start": x["start"], "end": x["end"], "midi": midi, "text": x.get("text", ""), "lead": True,
                    "talky": talky})
    return out


def off_syllables(P: np.ndarray, O: np.ndarray, lead_cls: np.ndarray, present_th: float = 0.5, onset_th: float = 0.5,
                  min_frames: int = 6, hints: dict | None = None) -> list[dict]:
    """Harmony notes where the lead is silent (the backing sings on its own): no words, «+»-free notes."""
    mask = lead_cls == 0
    Q = vc.apply_hints(P, hints, use_range=False).copy()
    Q[~mask, 0] = 1.0
    Q[~mask, 1:] = 0.0
    on = np.repeat(O[:, :1], 2, axis=1)                    # vc.decode reads column 0
    notes = vc.decode(Q, on, present_th, onset_th)
    return [{"start": x["start"], "end": x["end"], "midi": x["midi"], "text": "", "lead": False, "talky": x["talky"]}
            for x in notes if round((x["end"] - x["start"]) / vc.FRAME_S) >= min_frames]


def harmonize(wav: Path, lead: list[dict], device: str, x: np.ndarray | None = None, th: dict | None = None,
              hints: dict | None = None) -> dict:
    """The second and third voices for the lead notes (s) on this vocal track. hints (hints.py): the key,
    and above / below the melody for each voice."""
    model, mean, std, meta = load(device)
    th = {**meta.get("thresholds", {}), **(th or {})}
    y = vc.load16(wav)
    if x is None:
        x = vc.features(y, vc.load_rmvpe(device))
    n = len(x)
    lead_cls = lead_classes(lead, n)
    feats = np.concatenate([x.astype(np.float16), cqt(y, n), lead_onehot(lead_cls)], axis=1)
    P2, P3, O = predict(feats, model, mean, std, device)
    syl = [x for x in lead if str(x.get("text", "")) not in ("",)]
    dirs = (hints or {}).get("dir", {})
    v2 = on_syllables(P2, syl, th.get("present2", 0.5), hints, dirs.get(2)) +         off_syllables(P2, O[:, :1], lead_cls, th.get("present2", 0.5), hints=hints)
    v3 = on_syllables(P3, syl, th.get("present3", 0.5), hints, dirs.get(3)) +         off_syllables(P3, O[:, 1:], lead_cls, th.get("present3", 0.5), hints=hints)
    v2.sort(key=lambda z: z["start"])
    v3.sort(key=lambda z: z["start"])
    return {"v2": v2, "v3": v3, "frames": n}
