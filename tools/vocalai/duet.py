"""
A man and a woman singing: who sings each syllable (one, the other, both), heard on two stems.

  1. a separation model made for it (BS-RoFormer male / female, through audio-separator like the karaoke
     one) splits the vocal stem in a man's stem and a woman's stem;
  2. every syllable is described by what both stems hold there (level, voicing, pitch, whether they are two
     voices or one voice leaked into both) and by the voice-print of the unsplit voice against the two
     singers' own (taken where only one of them clearly sings);
  3. a small classifier trained on official duets (tools/train/duet_who.py) says man / woman / both, and a
     Viterbi pass keeps the singers in blocks;
  4. with that first answer each singer's voice-print is taken again, from the unsplit voice, and every syllable is
     compared with both: the separator goes by the register and gives a man's high notes to the woman, the
     voice-print does not. A second classifier hears all of it, twice.
"""
from __future__ import annotations

import json
import logging
import math
import re
from pathlib import Path

import numpy as np

GENDER_MODEL = "model_chorus_bs_roformer_ep_267_sdr_24.1275.ckpt"
WHO_MODEL = Path(__file__).resolve().parent / "models" / "duet_who.json"
SR = 16000
HOP = 0.01
EMB_WIN, EMB_HOP = 1.2, 0.2
PRINT_WINS = ((1.2, 0.25), (2.4, 0.45))     # voice-print windows of the second pass and how far a syllable looks (s)
# 4 s at a time: with long chunks the model gives the whole song to one of the two (best share of syllables with
# the right singer: 0.73 with 4 s, 0.72 with 8 s, 0.68 with 16 s, 0.45 with 24 s; 3-4 songs)
SPLIT = {"segment_size": 401, "override_model_segment_size": True, "overlap": 2, "batch_size": None, "pitch_shift": 0}


def split_voices(vocals: Path, male: Path, female: Path, model_dir: Path, progress=None):
    """vocals → the man's stem and the woman's stem (44.1 kHz stereo wav)."""
    import threading
    import time
    import soundfile as sf
    from audio_separator.separator import Separator
    import verify
    y, sr = sf.read(str(vocals), dtype="float32", always_2d=True)
    if y.shape[1] == 1:
        y = np.repeat(y, 2, axis=1)
    tmp = male.parent / "duet_src.wav"
    sf.write(str(tmp), y, sr, subtype="PCM_16")
    model_dir.mkdir(parents=True, exist_ok=True)
    sep = Separator(log_level=logging.ERROR, model_file_dir=str(model_dir), output_dir=str(male.parent),
                    output_format="WAV", use_soundfile=True, mdxc_params=dict(SPLIT))
    first = not (model_dir / GENDER_MODEL).exists()
    if progress and first:
        progress(1, "Descargando el modelo que separa hombre y mujer (527 MB, solo la primera vez)…")
    verify.separator_model(sep, GENDER_MODEL)
    res: dict = {}

    def job():
        try:
            res["files"] = sep.separate(str(tmp), custom_output_names={"male": male.stem, "female": female.stem})
        except Exception as e:  # noqa: BLE001
            res["error"] = e

    th = threading.Thread(target=job, daemon=True)
    t0 = time.time()
    th.start()
    expected = max(15.0, len(y) / sr * 0.3)
    while th.is_alive():
        th.join(2.0)
        if progress:
            progress(min(92.0, 5 + 87 * (time.time() - t0) / expected), f"Separando la voz del hombre y la de la mujer… ({int(time.time() - t0)} s)")
    if "error" in res:
        raise res["error"]
    if not male.exists() or not female.exists():
        raise RuntimeError(f"El separador no dejó las dos voces: {res.get('files')}")
    tmp.unlink(missing_ok=True)


def load16(path: Path) -> np.ndarray:
    import librosa
    import soundfile as sf
    y, sr = sf.read(str(path), dtype="float32", always_2d=True)
    y = y.mean(1)
    return librosa.resample(y, orig_sr=sr, target_sr=SR) if sr != SR else y


def _rms(y: np.ndarray, n: int) -> np.ndarray:
    h = int(SR * HOP)
    y = np.pad(y, (0, max(0, n * h - len(y))))[:n * h]
    return np.sqrt((y.reshape(n, h) ** 2).mean(1) + 1e-12)


def _midi(f0: dict, n: int):
    hz = np.asarray(f0["hz"], dtype=np.float64)[:n]
    cf = np.asarray(f0["conf"], dtype=np.float64)[:n]
    hz, cf = np.pad(hz, (0, n - len(hz))), np.pad(cf, (0, n - len(cf)))
    m = np.where(hz > 0, 69 + 12 * np.log2(np.maximum(hz, 1e-6) / 440.0), 0.0)
    return m, cf


def voice_prints(vocals: np.ndarray, embed) -> list:
    """[(centre of each window (s), its voice-print without what all of them share)] for each PRINT_WINS."""
    h = int(SR * HOP)
    n = len(vocals) // h
    r = _rms(vocals, n)
    loud = r > (np.percentile(r[r > 1e-3], 95) if (r > 1e-3).any() else 1.0) * 10 ** (-25 / 20)
    out = []
    for win, _ in PRINT_WINS:
        w = int(win / HOP / 2)
        c = np.array([k for k in range(60, n - 60, int(EMB_HOP / HOP)) if loud[max(0, k - w):k + w].mean() > 0.4], dtype=int)
        out.append((c * HOP, unit(embed([vocals[max(0, k - w) * h:(k + w) * h] for k in c])) if len(c) else np.zeros((0, 1))))
    return out


def unit(E: np.ndarray) -> np.ndarray:
    Z = E / (np.linalg.norm(E, axis=1, keepdims=True) + 1e-9)
    Z = Z - Z.mean(0)
    return Z / (np.linalg.norm(Z, axis=1, keepdims=True) + 1e-9)


def likeness(prints: list, who: np.ndarray, spans: list) -> np.ndarray:
    """
    Each syllable against the voice-print of the man and of the woman (and the difference), for each window size. The
    singers' own come from the windows where `who` has only one of them, and never from around the syllable itself.
    """
    T = np.asarray(spans, dtype=np.float64)
    out = []
    for (win, reach), (c, Z) in zip(PRINT_WINS, prints):
        tag = np.full(len(c), -1)
        for i, t in enumerate(c):
            got = set(who[(T[:, 1] > t - win / 2) & (T[:, 0] < t + win / 2)].tolist())
            if len(got) == 1 and got != {BOTH}:
                tag[i] = got.pop()
        S = np.zeros((len(T), 2))
        for j, (a, b) in enumerate(T):
            m = (a + b) / 2
            w = np.exp(-0.5 * ((c - m) / reach) ** 2)
            if w.sum() < 1e-3:
                continue
            z = (Z * w[:, None]).sum(0)
            z /= np.linalg.norm(z) + 1e-9
            for g in (MAN, WOMAN):
                e = (tag == g) & (np.abs(c - m) > win / 2 + 1.5)
                if e.sum() >= 5:
                    q = Z[e].mean(0)
                    S[j, g] = z @ q / (np.linalg.norm(q) + 1e-9)
        out += [S[:, 0], S[:, 1], S[:, 0] - S[:, 1]]
    return np.stack(out, axis=1)


class Heard:
    """What both stems hold over the whole song (10 ms frames) and the voice-prints. embed(y, segs) → [n, d]."""

    def __init__(self, vocals: np.ndarray, male: np.ndarray, female: np.ndarray, f0_m: dict, f0_f: dict, embed):
        h = int(SR * HOP)
        self.n = n = min(len(vocals), len(male), len(female)) // h
        self.y = (vocals[:n * h], male[:n * h], female[:n * h])
        self.r = [_rms(y, n) for y in self.y]
        top = float(np.percentile(self.r[0][self.r[0] > 10 ** (-60 / 20)], 95)) if (self.r[0] > 10 ** (-60 / 20)).any() else 1.0
        self.db = [np.maximum(-60.0, 20 * np.log10(r / top)) for r in self.r]
        self.mm, self.cm = _midi(f0_m, n)
        self.mf, self.cf = _midi(f0_f, n)
        self.vm = (self.cm > 0.5) & (self.db[1] > -32)
        self.vf = (self.cf > 0.5) & (self.db[2] > -32)
        # frame products for the coherence of the two stems (one voice leaked into both keeps its phase)
        a, b = (y.reshape(n, h) for y in self.y[1:])
        self.xy, self.xx, self.yy = (a * b).sum(1), (a * a).sum(1), (b * b).sum(1)
        self._prints(embed)
        self.prints = voice_prints(self.y[0], embed)

    def _prints(self, embed):
        """Voice-print windows of the voice and of each stem, compared with the two singers' centroids."""
        w, h = int(EMB_WIN / HOP), int(EMB_HOP / HOP)
        self.ec = np.arange(w // 2, max(w // 2 + 1, self.n - w // 2), h)     # window centres (frames)
        d = self.db[1] - self.db[2]
        loud = self.db[0] > -25
        s = int(SR * HOP)
        self.sims = np.zeros((len(self.ec), 6))
        self.live = np.array([loud[c - w // 2:c + w // 2].mean() > 0.4 for c in self.ec])
        solo = np.array([0 if not lv else self._solo(d, loud, c, w) for c, lv in zip(self.ec, self.live)])
        idx = np.flatnonzero(self.live)
        self.solo = solo
        self.enrolled = (int((solo == 1).sum()), int((solo == 2).sum()))
        self.similarity = 1.0
        if len(idx) == 0:
            return
        E = {}
        for k in range(3):
            v = embed([self.y[k][(c - w // 2) * s:(c + w // 2) * s] for c in self.ec[idx]])
            E[k] = v / (np.linalg.norm(v, axis=1, keepdims=True) + 1e-9)
        if min(self.enrolled) < 3:
            return
        mean = E[0].mean(0)                                      # the recording itself: common to both singers
        cen = []
        for g in (1, 2):
            c = E[0][solo[idx] == g].mean(0)
            cen.append(c / (np.linalg.norm(c) + 1e-9))
        self.similarity = float(cen[0] @ cen[1])
        cc = [c - mean for c in cen]
        cc = [c / (np.linalg.norm(c) + 1e-9) for c in cc]
        for k in range(3):
            X = E[k] - mean
            X /= np.linalg.norm(X, axis=1, keepdims=True) + 1e-9
            self.sims[idx, 2 * k], self.sims[idx, 2 * k + 1] = X @ cc[0], X @ cc[1]

    def stats(self) -> dict:
        """What tells a man + woman duet: time with only one of them clearly singing, their pitch, how alike they are."""
        out = {"live": int(self.live.sum()), "similarity": round(self.similarity, 3)}
        for g, name, m, v in ((1, "man", self.mm, self.vm), (2, "woman", self.mf, self.vf)):
            f = np.zeros(self.n, bool)
            for c in self.ec[self.solo == g]:
                f[c - 10:c + 10] = True
            f &= v
            out[name] = int((self.solo == g).sum())
            out[name + "_midi"] = round(float(np.median(m[f])), 1) if f.sum() > 20 else 0.0
            lev = self.db[0][f]
            out[name + "_db"] = round(float(np.median(lev)), 1) if f.sum() > 20 else -60.0
        return out

    def is_pair(self) -> bool:
        """
        A man and a woman: each one sings alone somewhere, their voice-prints are not the same person's, she is not the
        lower one and neither is just a backing voice. It rules out most duets of two men or two women, not a solo
        singer with their own backing voices: only ask when the song is known to be a duet (tools/train/duet_who.py others).
        """
        s = self.stats()
        return (min(self.enrolled) >= 3 and self.similarity < 0.8 and s["woman_midi"] - s["man_midi"] > -1
                and abs(s["woman_db"] - s["man_db"]) < 10)

    @staticmethod
    def _solo(d, loud, c, w):
        x = d[c - w // 2:c + w // 2][loud[c - w // 2:c + w // 2]]
        return 1 if np.percentile(x, 15) > 15 else 2 if np.percentile(x, 85) < -15 else 0

    def describe(self, s: float, e: float) -> np.ndarray:
        """The features of a syllable [s, e] (seconds)."""
        a = max(0, min(self.n - 2, int(s / HOP)))
        b = max(a + 6, min(self.n, int(math.ceil(e / HOP))))
        out = []
        for pad in (0, 40):                     # the syllable, and it with 0.4 s around
            i, j = max(0, a - pad), min(self.n, b + pad)
            lv = [10 * np.log10(np.mean(r[i:j] ** 2) + 1e-12) for r in self.r]
            dm, df = np.clip(lv[1] - lv[0], -40, 6), np.clip(lv[2] - lv[0], -40, 6)
            vm, vf = self.vm[i:j], self.vf[i:j]
            both = vm & vf
            diff = np.abs(self.mm[i:j] - self.mf[i:j])[both]
            same = float((diff < 0.6).mean()) if len(diff) else 0.0
            octv = float((np.abs(diff - 12) < 0.8).mean()) if len(diff) else 0.0
            other = float(((diff >= 0.6) & (np.abs(diff - 12) >= 0.8)).mean()) if len(diff) else 0.0
            coh = float(self.xy[i:j].sum() / math.sqrt(self.xx[i:j].sum() * self.yy[i:j].sum() + 1e-12))
            out += [dm / 10, df / 10, min(dm, df) / 10, np.clip(dm - df, -30, 30) / 10, vm.mean(), vf.mean(), both.mean(), same * both.mean(),
                    octv * both.mean(), other * both.mean(), coh]
            for v, m in ((vm, self.mm), (vf, self.mf)):
                out.append((float(np.median(m[i:j][v])) - 60) / 12 if v.any() else 0.0)
        c = (a + b) / 2
        w = np.exp(-0.5 * ((self.ec - c) / 25.0) ** 2) * self.live
        out += list((self.sims * w[:, None]).sum(0) / (w.sum() + 1e-6)) if w.sum() > 1e-3 else [0.0] * 6
        return np.array(out, dtype=np.float64)


def add_context(X: np.ndarray, spans: list, reach: float = 1.2) -> np.ndarray:
    """Each syllable with the mean of its neighbours (before and after apart)."""
    t = np.array([(s + e) / 2 for s, e in spans])
    out = []
    for i in range(len(X)):
        row = [X[i]]
        for lo, hi in ((-reach, 0.0), (0.0, reach)):
            k = np.flatnonzero((t - t[i] >= lo) & (t - t[i] <= hi))
            row.append(X[k].mean(0) if len(k) else X[i])
        out.append(np.concatenate(row))
    return np.array(out)


# ── the classifier ───────────────────────────────────────────────────────

GAPS = (0.06, 0.25, 0.8)        # silence between two syllables (s): the longer, the easier the singer changes
MAN, WOMAN, BOTH = 0, 1, 2


def gap_class(gap: float, new_line: bool = False) -> int:
    """The kind of step between two syllables: by the silence, inside a lyric line or into the next one."""
    return sum(gap > g for g in GAPS) + (len(GAPS) + 1 if new_line else 0)


def log_posteriors(model: dict, X: np.ndarray) -> np.ndarray:
    """X with context → log P(man, woman, both) of each syllable."""
    z = (X - np.array(model["mean"])) / np.array(model["std"])
    s = np.clip(z, -5, 5) @ np.array(model["coef"]).T + np.array(model["bias"])
    return s - np.logaddexp.reduce(s, axis=1, keepdims=True)


def decode(model: dict, L: np.ndarray, spans: list, lines: list, weight: float = 1.5) -> np.ndarray:
    """The likeliest sequence of singers. weight: how much the sound counts against the habit of not changing."""
    T, prior = np.array(model["trans"]), np.array(model["prior"])
    n = len(L)
    if n == 0:
        return np.zeros(0, dtype=int)
    e = weight * (L - prior)
    score, back = np.zeros((n, 3)), np.zeros((n, 3), dtype=int)
    score[0] = e[0] + prior
    for i in range(1, n):
        c = score[i - 1][:, None] + T[gap_class(spans[i][0] - spans[i - 1][1], lines[i] != lines[i - 1])]
        back[i], score[i] = c.argmax(0), c.max(0) + e[i]
    out = np.zeros(n, dtype=int)
    out[-1] = int(score[-1].argmax())
    for i in range(n - 1, 0, -1):
        out[i - 1] = back[i, out[i]]
    return out


CROSS_ST, CROSS_S, CROSS_LIKE, CROSS_TOP, CROSS_JUMP = 2.5, 0.6, 0.25, 76.0, 10.0


def crossed(heard) -> list:
    """
    [(start, end)] in frames where the separator left the woman in the man's stem and the man in hers, in the middle of what
    both hold: his stem sings well above hers and does not sound more like him than hers does. From where the two voices met
    (or one was silent) to where they meet again. In 18 official duets that is how two of three such passages are.
    """
    m, f, v, w = heard.mm, heard.mf, heard.vm, heard.vf
    up = v & w & (m - f >= CROSS_ST)
    d = np.flatnonzero(np.diff(np.concatenate([[0], up.astype(int), [0]])))
    runs: list = []
    for a, b in zip(d[::2], d[1::2]):
        if runs and a - runs[-1][1] < 0.35 / HOP and not (v & w & (m - f < -1))[runs[-1][1]:a].any():
            runs[-1][1], runs[-1][2] = b, runs[-1][2] + b - a
        else:
            runs.append([a, b, b - a])
    out: list = []

    def side(p, u, i: int, j: int) -> float | None:
        x = p[max(0, i):j][u[max(0, i):j]]
        return float(np.median(x)) if len(x) >= 8 else None

    for a, b, n in runs:
        if 0.2 <= n * HOP < CROSS_S and np.median(m[a:b][up[a:b]]) <= CROSS_TOP:
            # a short one: each voice goes on from the other's note and not from its own
            hm, hf = side(m, v, a, b), side(f, w, a, b)
            ends = [(side(m, v, i, j), side(f, w, i, j)) for i, j in ((a - 35, a - 3), (b + 3, b + 40))]
            ends = [z for z in ends if None not in z]
            if ends and hm - hf >= 5 and all(p < q for p, q in ends) \
                    and sum(abs(hm - p) + abs(hf - q) - abs(hf - p) - abs(hm - q) for p, q in ends) >= CROSS_JUMP * len(ends):
                out.append((max(0, a - 5), min(heard.n, b + 5)))
            continue
        if n * HOP < CROSS_S or np.median(m[a:b][up[a:b]]) > CROSS_TOP:         # that high it is a wrong pitch
            continue
        k = np.exp(-0.5 * ((heard.ec - (a + b) / 2) / max(30.0, (b - a) / 3)) ** 2) * heard.live
        if k.sum() < 1e-3:
            continue
        s = (heard.sims * k[:, None]).sum(0) / k.sum()
        if (s[2] - s[3]) - (s[4] - s[5]) > CROSS_LIKE:
            continue
        near = np.abs(m - f) < 1
        met = lambda i: v[i] and w[i] and (near[i] and abs(heard.db[1][i] - heard.db[2][i]) < 10 or m[i] < f[i] - 1)
        while a > 0 and not met(a - 1) and v[max(0, a - 20):a].any():
            a -= 1
        while b < heard.n and not met(b) and v[b:b + 20].any():
            b += 1
        out.append((a, b))
    return out


def uncross(spans: list, male: Path, female: Path, f0: dict) -> None:
    """The two stems and their pitch, exchanged in those frames (see crossed). In place."""
    import soundfile as sf
    a, sr = sf.read(str(male), dtype="float32", always_2d=True)
    b, _ = sf.read(str(female), dtype="float32", always_2d=True)
    n = min(len(a), len(b))
    k = np.zeros(int(n / sr / HOP) + 2, np.float32)
    for i, j in spans:
        k[i:j] = 1
        for key in ("hz", "conf", "db"):
            x, y = f0["male"][key], f0["female"][key]
            j2 = min(j, len(x), len(y))
            x[i:j2], y[i:j2] = y[i:j2], x[i:j2]
    k = np.interp(np.arange(n) / sr, np.arange(len(k)) * HOP, np.convolve(k, np.ones(3, np.float32) / 3, mode="same")).astype(np.float32)[:, None]
    x, y = a[:n] * (1 - k) + b[:n] * k, b[:n] * (1 - k) + a[:n] * k
    sf.write(str(male), x, sr, subtype="PCM_16")
    sf.write(str(female), y, sr, subtype="PCM_16")


def bridge(m: np.ndarray, v: np.ndarray, db: np.ndarray, longest: float = 0.5) -> tuple[np.ndarray, np.ndarray]:
    """A held note whose pitch is lost for a moment (vibrato, the other voice over it) while it sounds as loud: it goes on."""
    m, v = m.copy(), v.copy()
    d = np.flatnonzero(np.diff(np.concatenate([[1], v.astype(int), [1]])))
    for a, b in zip(d[::2], d[1::2]):
        if a < 10 or b + 10 > len(v) or (b - a) * HOP > longest:
            continue
        x, y = m[a - 10:a][v[a - 10:a]], m[b:b + 10][v[b:b + 10]]
        if len(x) < 4 or len(y) < 4 or abs(np.median(x) - np.median(y)) > (1.5 if (b - a) * HOP > 0.2 else 3.5):
            continue
        if db[a:b].min() > max(-26.0, min(np.median(db[a - 10:a]), np.median(db[b:b + 10])) - 8):
            m[a:b], v[a:b] = np.linspace(np.median(x), np.median(y), b - a), True
    return m, v


def bridge_f0(f0: dict) -> dict:
    n = len(f0["hz"])
    m, c = _midi(f0, n)
    was = (c > 0.35) & (m > 0)
    m2, v = bridge(m, was, np.asarray(f0["db"], dtype=np.float64))
    new = v & ~was
    hz, conf = np.asarray(f0["hz"], dtype=np.float64), np.asarray(f0["conf"], dtype=np.float64)
    return {**f0, "hz": np.where(new, 440 * 2 ** ((m2 - 69) / 12), hz).tolist(), "conf": np.where(new, 0.6, conf).tolist()}


def fill(f0: dict, a: int, b: int, m0: float, m1: float) -> None:
    """The frames [a, b) of a held note the separator lost, from one pitch to the other. In place."""
    n = max(0, min(b, len(f0["hz"])) - a)
    f0["hz"][a:a + n] = (440 * 2 ** ((np.linspace(m0, m1, n) - 69) / 12)).tolist()
    f0["conf"][a:a + n] = [0.6] * n
    f0["db"][a:a + n] = [max(-20.0, x) for x in f0["db"][a:a + n]]


def unleak(heard, f0: dict, own: dict, who: dict) -> list:
    """
    What a word still has of the other one: a stretch on the other's note, louder there and away from the rest of the
    word, and all that sounds after they were silent for a while and the other one sings. f0 in place.
    → [(singer, first frame, last, their pitch there or None when they are silent)], for the stem and the notes.
    """
    out: list = []
    n = min([heard.n] + [len(f0[g]["hz"]) for g in f0])
    p = {g: _midi(f0[g], n) for g in f0}
    words = {g: sorted((w["chars"][0]["start"], (li, wi)) for li, line in enumerate(own[g]["lines"]) for wi, w in enumerate(line["words"]) if w.get("chars"))
             for g in f0}
    for g in f0:
        o = 1 - g
        (m, c), (mo, co) = p[g], p[o]
        live = (c > 0.35) & (m > 0) & (np.asarray(f0[g]["db"][:n]) > -45)
        same = live & (co > 0.35) & (np.abs(m - mo) < 0.8) & (heard.db[1 + o][:n] > heard.db[1 + g][:n])
        for k, (s, key) in enumerate(words[g]):
            a, last = int(s / HOP), int(words[g][k + 1][0] / HOP) if k + 1 < len(words[g]) else n
            v = np.flatnonzero(live[a:last])
            far = np.flatnonzero(np.diff(v) * HOP > SILENT)
            if len(far):
                e = a + int(v[far[0] + 1])
                if any(e * HOP - 0.5 < t < last * HOP for t, _ in words[o]):
                    f0[g]["conf"][e:last] = [0.0] * (min(last, len(f0[g]["conf"])) - e)
                    out.append((g, e, last, None))
                    last = e
            if who.get(key) != g:                           # of both: only if each says it at another time
                there = own[o]["lines"][key[0]]["words"][key[1]].get("chars")
                if who.get(key) != BOTH or not there or abs(there[0]["start"] - s) < 1:
                    continue
            b = min(n, last, a + int(3 / HOP))
            z = same[a:b]
            mine = live[a:b] & ~z
            d = np.flatnonzero(np.diff(np.concatenate([[0], z.astype(int), [0]])))
            runs: list = []
            for i, j in zip(d[::2], d[1::2]):
                if runs and i - runs[-1][1] < 8 and not (mine[runs[-1][1]:i] & (np.abs(m[a + runs[-1][1]:a + i] - m[a + i]) > 3)).any():
                    runs[-1][1] = j
                else:
                    runs.append([i, j])
            for i, j in runs:
                near = np.zeros(b - a, bool)
                near[max(0, i - 60):j + 60] = True
                near[i:j] = False
                near &= mine
                if j - i < 10 or near.sum() < 20 or abs(np.median(m[a + i:a + j]) - np.median(m[a:b][near])) < 3:
                    continue
                after = np.flatnonzero(near[j:j + 20])
                if len(after):                              # their own note comes right after: the word begins on it
                    p1 = float(np.median(m[a:b][j:j + 40][near[j:j + 40]]))
                    fill(f0[g], a + i, a + j + int(after[0]), p1, p1)
                    out.append((g, a + i, a + j + int(after[0]), p1))
                else:
                    f0[g]["conf"][a + i:a + j] = [0.0] * (j - i)
                    out.append((g, a + i, a + j, None))
    return out


def mute(wav: Path, spans: list) -> None:
    """Those frames of a stem, silent."""
    import soundfile as sf
    x, sr = sf.read(str(wav), dtype="float32", always_2d=True)
    k = np.ones(int(len(x) / sr / HOP) + 2, np.float32)
    for a, b in spans:
        k[a:b] = 0
    k = np.convolve(k, np.ones(3, np.float32) / 3, mode="same")
    k[0] = k[-1] = 1
    sf.write(str(wav), x * np.interp(np.arange(len(x)) / sr, np.arange(len(k)) * HOP, k).astype(np.float32)[:, None], sr, subtype="PCM_16")


def their_pitch(notes: list, spans: list, f0: dict) -> None:
    """The notes that lie mostly in frames whose pitch unleak corrected, and those that went on where they are silent. In place."""
    m, c = _midi(f0, len(f0["hz"]))
    live = (c > 0.35) & (m > 0) & (np.asarray(f0["db"]) > -45)
    for x in list(notes):
        for a, b, p in spans:
            if p is None:
                i = int(x["start"] / HOP)
                if a - 1 <= i < b - 2 and x["text"] == "+":
                    notes.remove(x)
                    break
                v = np.flatnonzero(live[i:a])
                if i < a and x["end"] > a * HOP and len(v) > 4:
                    x["end"], x["midi"] = round((i + int(v[-1]) + 1) * HOP, 3), int(round(float(np.median(m[i:a][v]))))
                continue
            if min(x["end"], b * HOP) - max(x["start"], a * HOP) > 0.5 * (x["end"] - x["start"]):
                x["midi"] = int(round(p))


def stray_pitch(notes: list, f0: dict) -> int:
    """A short note at the end of a line, hardly voiced and a long way from the one before: it stays on that one. In place."""
    m, c = _midi(f0, len(f0["hz"]))
    n = 0
    order = sorted(notes, key=lambda x: x["start"])
    for i in range(1, len(order)):
        x, y = order[i - 1], order[i]
        z = slice(int(y["start"] / HOP), int(y["end"] / HOP) + 1)
        v = c[z] > 0.35
        if (y["line"] == x["line"] and (i + 1 == len(order) or order[i + 1]["line"] != y["line"]) and y["end"] - y["start"] < 0.35
                and abs(y["midi"] - x["midi"]) > 9 and (not v.any() or v.mean() < 0.6 or abs(float(np.median(m[z][v])) - y["midi"]) > 3) and y["start"] - x["end"] < 0.4):
            y["midi"] = x["midi"]
            n += 1
    return n


def one_octave(notes: list, f0: dict) -> int:
    """
    The notes model may jump an octave for a few phrases when it hears one singer alone. Every note goes back to
    the octave most of the voice is written in (what is sung, or the whole voice moved to the game's range).
    Changes the notes in place and returns how many.
    """
    m, c = _midi(f0, len(f0["hz"]))
    off = []
    for x in notes:
        i, j = int(x["start"] / HOP), max(int(x["start"] / HOP) + 1, int(math.ceil(x["end"] / HOP)))
        v = m[i:j][c[i:j] > 0.5]
        off.append(round((x["midi"] - float(np.median(v))) / 12) if len(v) >= 4 else None)
    known = [o for o in off if o is not None]
    if not known:
        return 0
    usual = int(np.median(known))
    n = 0
    for x, o in zip(notes, off):
        if o is not None and o != usual:
            x["midi"] += 12 * (usual - o)
            n += 1
    return n


def words_of(notes: list) -> list:
    """The words of the melody: [(line, word, [(start, end) of each syllable])] in time order."""
    out: list = []
    where: dict = {}
    for x in sorted(notes, key=lambda z: z["start"]):
        key = (x["line"], x["word"])
        if str(x.get("text", "")).startswith("+"):
            if key in where:
                sy = where[key][2]
                sy[-1] = (sy[-1][0], max(sy[-1][1], x["end"]))
            continue
        if key not in where:
            where[key] = (x["line"], x["word"], [])
            out.append(where[key])
        where[key][2].append((x["start"], x["end"]))
    return out


def alone(words: list, who: dict, n: int) -> dict:
    """{MAN: mask, WOMAN: mask} over the n frames of the song: where only that singer sings (with the breaths inside)."""
    out = {g: np.zeros(n, bool) for g in (MAN, WOMAN)}
    for i, (li, wi, sy) in enumerate(words):
        g = who.get((li, wi))
        if g not in out:
            continue
        a, b = sy[0][0], sy[-1][1]
        after = words[i + 1] if i + 1 < len(words) else None
        room = (after[2][0][0] if after else b + 1.5) - b
        same = after is not None and who.get(after[:2]) == g
        b += max(0.0, room if same and room < 2.5 else min(1.5, room - 0.05))      # a held end, up to the next word
        before = words[i - 1][2][-1][1] if i else 0.0
        out[g][int(max(a - 0.1, min(a, before + 0.02)) / HOP):int(b / HOP)] = True
    return out


def handed_over(heard, notes: list, who: dict) -> list:
    """
    The held end of a word that is really the other one coming in under it («heart…» → his «oh ohh»): the voice-print
    turns into the other's and their own stem sounds there. → [(the other singer, start, end, the word)]
    """
    words = [w for w in words_of(notes) if w[:2] in who]
    spans = [sp for _, _, sy in words for sp in sy]
    labels = np.array([who[w[:2]] for w in words for _ in w[2]])
    out = []
    for i, (li, wi, sy) in enumerate(words):
        g, (a, b) = who[(li, wi)], sy[-1]
        if g == BOTH:
            continue
        b = min(b, words[i + 1][2][0][0]) if i + 1 < len(words) else b
        ts = np.arange(a + 0.3, b, 0.1)
        if len(ts) < 6:
            continue
        o = 1 - g
        like = np.array([likeness(heard.prints, np.append(labels, BOTH), spans + [(t - 0.05, t + 0.05)])[-1, 2] for t in ts])
        other = like > 0.05 if o == MAN else like < -0.05
        k = len(ts) - 1
        while k >= 0 and not other[k] and ts[-1] - ts[k] < 0.5:       # the next word's own voice already colours the last windows
            k -= 1
        j = k
        while j >= 0 and other[j]:
            j -= 1
        if k - j < 5:
            continue
        i0 = int(max(a + 0.3, ts[j + 1] - 0.5) / HOP)
        loud = np.flatnonzero(heard.db[1 + o][i0:int(ts[k] / HOP)] > -22)
        near = heard.db[1 + o][i0:int(ts[k] / HOP)] > -30
        if len(loud) * HOP >= 0.1 and near.sum() * HOP >= 0.2:
            out.append((o, round((i0 + int(loud[0])) * HOP, 3), round(b, 3), (li, wi)))
    return out


# a note this steady (semitones) under HELD or more syllables is held through them: measured on 23 official duets, 24 of
# those 27 syllables were not in that singer's track (with two syllables it is a coin toss)
HELD, STEADY = 3, 0.4
# they never end what somebody sings: with the next word in the other's voice, they are the other's too
JOINS = set("the a an and of my your el la los las un una de del y mi tu".split())


def held_through(heard, notes: list, who: dict) -> list:
    """
    Words given to both where one of them only holds the last note: they are the other's. Changes who.
    → [(the one who holds, start, end)]
    """
    words = [w for w in words_of(notes) if w[:2] in who]
    syl = [(k, a, b) for k, w in enumerate(words) for a, b in w[2]]
    out = []

    def steady(g, i, j):
        x = slice(int(max(0.0, syl[i][1] - 0.2) / HOP), int((syl[j][1] + 0.1) / HOP))
        m, v = (heard.mm, heard.vm) if g == MAN else (heard.mf, heard.vf)
        return v[x].mean() >= 0.97 and np.percentile(m[x], 97) - np.percentile(m[x], 3) < STEADY if x.stop > x.start else False

    for g in (MAN, WOMAN):
        i = 0
        while i < len(syl):
            j = i
            while j < len(syl) and who[words[syl[j][0]][:2]] == BOTH and syl[j][1] - syl[i][1] < 1.5 * (j - i + 1) and steady(g, i, j):
                j += 1
            if j - i >= HELD and not steady(1 - g, i, j - 1):
                for k in {syl[n][0] for n in range(i, j)}:
                    who[words[k][:2]] = 1 - g
                out.append((g, syl[i][1], syl[j - 1][2]))
            i = max(j, i + 1)
    return out


def loose_joins(notes: list, who: dict) -> int:
    """«The» left alone at the end of what one sings, when the other one goes on: it is the other's. Changes who."""
    words = [w for w in words_of(notes) if w[:2] in who]
    text = {(x["line"], x["word"]): re.sub(r"\W", "", str(x.get("text", "")).lower()) for x in reversed(notes) if not str(x.get("text", "")).startswith("+")}
    n = 0
    for w, after in reversed(list(zip(words, words[1:]))):
        c, o = who[w[:2]], who[after[:2]]
        if text.get(w[:2]) in JOINS and o != BOTH and c != o and after[2][0][0] - w[2][-1][1] < BREATH:
            who[w[:2]] = o
            n += 1
    return n


def strays(heard, notes: list, who: dict, least: float = 0.4) -> list:
    """
    What one sings with no word of the lyrics under it and the separator left in the other's stem (a low «yeah» of his
    in hers): the voice-print says so. → [(the singer, start, end, None)]
    """
    from duet_words import SURE, stretches
    free = np.ones(heard.n, bool)
    for x in notes:
        free[int(x["start"] / HOP):int(x["end"] / HOP) + 1] = False
    ask = {g: singing(heard, notes, who, g) for g in (MAN, WOMAN)}
    out = []
    for g in (MAN, WOMAN):
        o = 1 - g
        for a, b in stretches(heard, o):
            i = np.arange(int(a / HOP), min(heard.n, int(b / HOP)))
            i = i[free[i] & (heard.db[1 + o][i] > heard.db[1 + g][i] + 3)]
            for k in np.split(i, np.flatnonzero(np.diff(i) > 10) + 1):
                if len(k) * HOP < least:
                    continue
                s, e = float(k[0] * HOP), float((k[-1] + 1) * HOP)
                if ask[g](s, e) >= SURE and ask[o](s, e) < 0.3:
                    out.append((g, round(s, 3), round(e, 3), None))
    return out


def together(heard, notes: list, who: dict, told: dict | None = None) -> dict:
    """
    A word or two given to one, in the middle of what both sing (or the first of the line): when they sing the same
    note the separator leaves it all in one stem. Both sing it. Measured on 23 official duets: of 2 syllables or
    fewer in the middle 45 of 70 are of both, of 1 at the start of a line 25 of 37. Changes who.
    → {singer: frames} where that singer's stem is empty and has to be the unsplit voice
    """
    words = [w for w in words_of(notes) if w[:2] in who]
    text = {(x["line"], x["word"]): re.sub(r"\W", "", str(x.get("text", "")).lower()) for x in reversed(notes) if not str(x.get("text", "")).startswith("+")}
    lent = {g: np.zeros(heard.n, bool) for g in (MAN, WOMAN)}
    near = lambda a, b: a[0] == b[0] and b[2][0][0] - a[2][-1][1] < BREATH
    was = [who[w[:2]] for w in words]
    i = 0
    while i < len(words):
        j = i
        while j + 1 < len(words) and was[j + 1] == was[i] and near(words[j], words[j + 1]):
            j += 1
        run, g = words[i:j + 1], was[i]
        before = i > 0 and was[i - 1] == BOTH and near(words[i - 1], words[i])
        starts = i == 0 or words[i - 1][0] != words[i][0]
        after = j + 1 < len(words) and was[j + 1] == BOTH and near(words[j], words[j + 1])
        long = sum(len(w[2]) for w in run)
        if g != BOTH and after and (before and long <= 2 or starts and long == 1) \
                and not any(text.get(w[:2]) in ADLIB or (told or {}).get(w[:2]) for w in run):
            o = 1 - g
            for w in run:
                who[w[:2]] = BOTH
                x = slice(int(max(0.0, w[2][0][0] - 0.05) / HOP), int(w[2][-1][1] / HOP) + 3)
                lent[o][x] = heard.db[1 + o][x] < heard.db[1 + g][x] - 15
        i = j + 1
    return lent


def hidden(heard, own: dict, who: dict, longest: float = 0.85, least: float = 0.3) -> list:
    """
    An «oh» that began before, under the other's last word: the separator left both in the other's stem. The unsplit
    voice has two notes there, and one of them is what is left, very low, in this singer's stem.
    Moves the start of the word. → [(singer, start, where it began to be heard)]
    """
    y, out = heard.y[0], []
    size, half = 65536, int(0.08 * SR)
    hz = np.fft.rfftfreq(size, 1 / SR)
    grid = np.arange(50, 79, 0.5)
    bins = np.array([[np.abs(hz - h * 440 * 2 ** ((m - 69) / 12)).argmin() for h in range(1, 7)] for m in grid])
    w = 1 / np.sqrt(np.arange(1, 7))

    def two(i: int, p: float) -> bool:
        z = y[max(0, i * SR // 100 - half):i * SR // 100 + half]
        v = (np.abs(np.fft.rfft(z * np.hanning(len(z)), size))[bins] * w).sum(1)
        d = np.abs(grid - p)
        o = np.abs((grid - p + 6) % 12 - 6)                                  # an octave away is the same voice
        mine, other = v[d < 1].max(initial=0.0), v[(o > 1.6) & (np.abs(o - 5) > 0.8)].max(initial=0.0)
        return min(mine, other) > 0.45 * v.max()

    for g in (MAN, WOMAN):
        m = heard.mm if g == MAN else heard.mf
        mine, theirs = heard.db[1 + g], heard.db[2 - g]
        own_here = (mine > theirs - 16) & (mine > -30)
        for li, line in enumerate(own[g]["lines"]):
            for wi, x in enumerate(line["words"]):
                if not x.get("chars") or re.sub(r"\W", "", x["text"].lower()) not in ADLIB:
                    continue
                c = int(x["chars"][0]["start"] / HOP)
                busy = max([int(z["chars"][-1]["end"] / HOP) for q in own[g]["lines"] for z in q["words"] if z.get("chars") and z["chars"][0]["start"] < x["chars"][0]["start"]], default=0)
                while c > busy and (own_here[max(0, c - 8):c]).any():                          # to where its own stem begins
                    c -= 1
                first, good, n, gap = c, 0, 0, 0
                for i in range(c - 2, max(busy, c - int(longest / HOP)), -4):
                    if theirs[i] < -30:
                        break
                    n += 1
                    if two(i, m[i]):
                        first, good, gap = i, good + 1, 0
                    else:
                        gap += 1
                        if gap > 3:
                            break
                n -= gap
                if least <= (c - first) * HOP < longest - 0.05 and good >= 0.65 * n:
                    out.append((g, round(first * HOP, 3), round(c * HOP, 3)))
                    x["chars"][0]["start"] = x["start"] = round(first * HOP, 3)
    return out


def lift(stem: Path, raw: Path, f0: dict, f0_raw: dict, a: float, b: float) -> None:
    """[a, b] of the stem again from the separation as it came, as loud as what follows (see hidden). In place."""
    import soundfile as sf
    y, sr = sf.read(str(stem), dtype="float32", always_2d=True)
    z, _ = sf.read(str(raw), dtype="float32", always_2d=True)
    i, j = int(a * sr), min(int(b * sr), len(y), len(z))
    part = z[i:j]
    loud = lambda q: float(np.sqrt(np.mean(q ** 2)) + 1e-7)
    y[i:j] = part * min(100.0, loud(y[j:j + int(0.4 * sr)]) / loud(part))
    sf.write(str(stem), y, sr, subtype="PCM_16")
    for key in ("hz", "conf", "db"):
        f0[key][int(a / HOP):int(b / HOP)] = f0_raw[key][int(a / HOP):int(b / HOP)] if key != "db" else [-10.0] * (int(b / HOP) - int(a / HOP))


SILENT = 0.8                    # s: a word does not go on after this long without voice
HELD_FIRST = 0.5                # s: held this long before the other one's word, it is their own note
SAME = 0.3                      # s: 98 % of the syllables both say start at the same time in the official duets


def same_start(voices: dict) -> int:
    """The syllables both say at almost the same time, at the same time: where the first one starts. {singer: notes}, in place."""
    a, b = (sorted(voices[g], key=lambda x: x["start"]) for g in (MAN, WOMAN))
    key = lambda x: (x["line"], x["word"], x["text"])
    where: dict = {}
    for y in b:
        where.setdefault(key(y), []).append(y)
    n = 0
    for x in a:
        if x["text"].startswith("+"):
            continue
        y = min(where.get(key(x), []), key=lambda q: abs(q["start"] - x["start"]), default=None)
        if y is None or not 0.02 < abs(y["start"] - x["start"]) < SAME:
            continue
        late, notes = (x, a) if x["start"] > y["start"] else (y, b)
        t = min(x["start"], y["start"])
        i = next(k for k, q in enumerate(notes) if q is late)
        if i and notes[i - 1]["end"] > t:
            if t - notes[i - 1]["start"] < 0.06:
                continue
            notes[i - 1]["end"] = t
        late["start"] = t
        n += 1
    return n


def still_sounding(heard, masks: dict, who: dict, words: list, f0_all: dict) -> dict:
    """
    {g: frames} where g is taken to be alone but the whole voice has the held note of the other one, who began their
    word just before, and g's own stem holds another note, louder: there the whole voice is not g's.
    """
    m, c = _midi(f0_all, heard.n)
    out = {}
    for g in (MAN, WOMAN):
        a, b = (heard.mm, heard.vm, heard.db[1]), (heard.mf, heard.vf, heard.db[2])
        (mine, v, db), (mo, vo, dbo) = (a, b) if g == MAN else (b, a)
        near = np.zeros(heard.n, bool)
        for li, wi, sy in words:
            if who.get((li, wi)) == 1 - g:
                near[int(sy[0][0] / HOP):int((sy[-1][0] + 1.5) / HOP)] = True
        far = np.abs(mine - mo)
        f = near & masks[g][:heard.n] & v & vo & (c > 0.35) & (np.abs(m - mo) < 1.5) & (far >= 3) & (db > dbo + 6)
        f = np.convolve(f.astype(int), np.ones(5, int), mode="same") >= 4
        out[g] = (np.convolve(f.astype(int), np.ones(21, int), mode="same") > 0) & masks[g][:heard.n]
    return out


def same_end(voices: dict, who: dict, f0: dict) -> int:
    """
    The last syllable of a word both begin together, cut short in one of them because the voice was lost for a moment
    («juntos»): it lasts as long as the other's, on their own notes. voices {singer: notes}, in place; how many.
    """
    def group(notes, i):
        j = i + 1
        while j < len(notes) and notes[j]["text"].startswith("+") and (notes[j]["line"], notes[j]["word"]) == (notes[i]["line"], notes[i]["word"]):
            j += 1
        return j

    n = 0
    for g in (MAN, WOMAN):
        m, c = _midi(f0[g], len(f0[g]["hz"]))
        live = (c > 0.35) & (m > 0) & (np.asarray(f0[g]["db"]) > -45)
        mine, theirs = (sorted(voices[x], key=lambda q: q["start"]) for x in (g, 1 - g))
        for x in [q for q in mine if not q["text"].startswith("+") and who.get((q["line"], q["word"])) == BOTH]:
            i = next(k for k, q in enumerate(mine) if q is x)
            j = next((k for k, q in enumerate(theirs) if q["text"] == x["text"] and (q["line"], q["word"]) == (x["line"], x["word"])
                      and abs(q["start"] - x["start"]) < 0.03), None)
            if j is None:
                continue
            last, piece = mine[group(mine, i) - 1], theirs[j:group(theirs, j)]
            a, b = last["end"], piece[-1]["end"]
            if group(mine, i) < len(mine):
                b = min(b, mine[group(mine, i)]["start"])
            sound = live[int(a / HOP):int(b / HOP)]
            if not 0.12 < b - a < 0.8 or not len(sound) or sound.mean() < 0.3:
                continue
            for q in piece:
                s, e = max(a, q["start"]), min(b, q["end"])
                if e - s < 0.05:
                    continue
                v = live[int(s / HOP):int(e / HOP)]
                p = int(round(float(np.median(m[int(s / HOP):int(e / HOP)][v])))) if v.sum() >= 5 else last["midi"]
                if abs(p - last["midi"]) in (1, 2, 3, 4, 5) and s > a + 0.05:
                    last = {**last, "text": "+", "start": s, "end": e, "midi": p}
                    voices[g].append(last)
                else:
                    last["end"] = e
            n += 1
        voices[g].sort(key=lambda q: q["start"])
    return n


def cut_tails(voices: dict, who: dict) -> int:
    """
    The end of a held word that is the other's next word leaked in («new…» climbing with his «we walked home»): the «+»
    with the same pitch as a word only the other one says. voices {singer: notes}, changed in place; how many.
    """
    n = 0
    for g in (MAN, WOMAN):
        theirs = [x for x in voices[1 - g] if who.get((x["line"], x["word"])) == 1 - g]
        notes = sorted(voices[g], key=lambda x: x["start"])
        out: list = []
        cut = None
        for x in notes:
            k = (x["line"], x["word"])
            if x["text"] != "+":
                cut = None
            elif cut == k or any(abs(x["midi"] - y["midi"]) <= 1 and min(x["end"], y["end"]) - max(x["start"], y["start"]) > 0.5 * (x["end"] - x["start"])
                                 and x["start"] - 0.1 < y["start"] < x["start"] + HELD_FIRST for y in theirs):
                cut = k
                n += 1
                continue
            out.append(x)
        voices[g][:] = out
    return n


def said_alone(words: list, who: dict, n: int) -> dict:
    """{singer: frames} of the words only they say, without what is around."""
    out = {g: np.zeros(n, bool) for g in (MAN, WOMAN)}
    for li, wi, sy in words:
        if who.get((li, wi)) in out:
            out[who[(li, wi)]][int(sy[0][0] / HOP):int(sy[-1][1] / HOP)] = True
    return out


def only_other(heard, masks: dict, f0_all: dict, said: dict, least: float = 0.15) -> dict:
    """
    {g: frames} where the other one sings alone and a single voice sounds (the other's own stem is silent: the separator
    left it in g's), or where g's stem has the other's melody and the other's stem what g still holds (they come out crossed).
    It is not g holding their last word.
    """
    out = {}
    m, c = _midi(f0_all, heard.n)
    for g in (MAN, WOMAN):
        own, other = heard.db[1 + g], heard.db[2 - g]
        f = masks[1 - g][:heard.n] & (own > heard.db[0] - 6)
        mine, v = (heard.mm, heard.vm) if g == MAN else (heard.mf, heard.vf)
        f &= (own > other + 15) | said[1 - g] & v & (c > 0.5) & (own > other) & (np.abs(mine - m) < 0.6)
        d = np.flatnonzero(np.diff(np.concatenate([[0], f.astype(int), [0]])))
        for a, b in zip(d[::2], d[1::2]):
            if (b - a) * HOP < least:
                f[a:b] = False
        out[g] = f
    return out


def own_stems(vocals: Path, stems: dict, f0: dict, f0_all: dict, masks: dict, work: Path, over: list = (), heard=None, said=None,
              lent: dict | None = None) -> tuple[dict, dict]:
    """
    The voice of each singer: their stem, and the unsplit voice where they sing alone. The separator goes by the
    timbre, and a man's high notes may end in the woman's stem. lent: see together. → ({g: wav}, {g: f0})
    """
    import soundfile as sf
    full, sr = sf.read(str(vocals), dtype="float32", always_2d=True)
    wavs, pitch = {}, {}
    mute = only_other(heard, masks, f0_all, said) if heard is not None else {}
    if lent:
        masks = {g: np.concatenate([masks[g][:len(lent[g])] | lent[g][:len(masks[g])], masks[g][len(lent[g]):]]) for g in masks}
    for g, name in ((MAN, "man"), (WOMAN, "woman")):
        y, sr2 = sf.read(str(stems[g]), dtype="float32", always_2d=True)
        n = min(len(y), len(full))
        m = masks[g].astype(np.float32)
        m = np.convolve(m, np.ones(3, np.float32) / 3, mode="same")                 # 30 ms of fade
        k = np.interp(np.arange(n) / sr, np.arange(len(m)) * HOP, m).astype(np.float32)[:, None]
        for o, a, b, _ in over:
            if o != g:                                      # what the other one took over is not theirs
                y[int(a * sr2):int(b * sr2)] = 0
        if g in mute:
            z = np.convolve(mute[g].astype(np.float32), np.ones(3, np.float32) / 3, mode="same")
            y[:n] *= 1 - np.interp(np.arange(n) / sr, np.arange(len(z)) * HOP, z).astype(np.float32)[:, None]
        src = full[:n] if full.shape[1] == y.shape[1] else full[:n].mean(1, keepdims=True)
        out = work / f"own_{name}.wav"
        sf.write(str(out), y[:n] * (1 - k) + src * k, sr2, subtype="PCM_16")
        wavs[g] = out
        q = {**f0[g]}
        for key in ("hz", "conf", "db"):
            v = list(q[key])
            for i in np.flatnonzero(masks[g][:min(len(v), len(f0_all[key]))]):
                v[i] = f0_all[key][i]
            if g in mute:
                for i in np.flatnonzero(mute[g][:len(v)]):
                    v[i] = -80.0 if key == "db" else 0.0
            for o, a, b, _ in over:
                if o != g:
                    v[int(a / HOP):int(b / HOP)] = [-80.0 if key == "db" else 0.0] * len(v[int(a / HOP):int(b / HOP)])
            q[key] = v
        pitch[g] = q
    return wavs, pitch


def heard_alone(heard, f0_all: dict, masks: dict):
    """The same Heard with each singer as the whole voice where they sing alone (for duet_words)."""
    import copy
    h = copy.copy(heard)
    m, c = _midi(f0_all, h.n)
    v = (c > 0.5) & (h.db[0] > -32)
    h.db = [h.db[0], np.where(masks[MAN][:h.n], h.db[0], h.db[1]), np.where(masks[WOMAN][:h.n], h.db[0], h.db[2])]
    h.mm, h.vm = np.where(masks[MAN][:h.n], m, h.mm), np.where(masks[MAN][:h.n], v, h.vm)
    h.mf, h.vf = np.where(masks[WOMAN][:h.n], m, h.mf), np.where(masks[WOMAN][:h.n], v, h.vf)
    h.mm, h.vm = bridge(h.mm, h.vm, h.db[1])
    h.mf, h.vf = bridge(h.mf, h.vf, h.db[2])
    return h


def singing(heard: Heard, notes: list, who: dict, g: int):
    """(start, end) → how likely the singer g is to sound there, alone or with the other one."""
    model = json.loads(WHO_MODEL.read_text(encoding="utf-8"))["second"]
    words = [w for w in words_of(notes) if w[:2] in who]
    spans = [sp for _, _, sy in words for sp in sy]
    labels = np.array([who[w[:2]] for w in words for _ in w[2]])
    X = [heard.describe(a, b) for a, b in spans]

    def ask(a: float, b: float) -> float:
        x = add_context(np.array([heard.describe(a, b)] + X), [(a, b)] + spans)[:1]
        # the span itself has no label: it only asks
        f = likeness(heard.prints, np.concatenate([labels, [BOTH]]), spans + [(a, b)])[-1:]
        p = np.exp(log_posteriors(model, np.concatenate([x, f], axis=1)))[0]
        return float(p[g] + p[BOTH])
    return ask


# after the classifier: a stem this quiet (dB / 10 under the vocals) sings nothing; one voice (a silent stem, or both
# with the same pitch) for LEAST s without a breath belongs to whom the voice-print says by CLEAR
MUTE, ONE_VOICE, UNISON, CLEAR, LEAST, BREATH = -3.5, -2.8, 0.8, 0.2, 0.6, 0.35
# «oh», «yeah»… with the same pitch in both stems is one voice split in two, not two people improvising the same
ADLIB, ADLIB_CLEAR = set("oh ooh ohh yeah hey ah mm mmm hmm whoa woah no uh eh ay".split()), 0.1


def one_voice(path: np.ndarray, S: np.ndarray, X: np.ndarray, like: np.ndarray, spans: list, lines: list, adlib: np.ndarray | None = None) -> np.ndarray:
    """The syllables that only one can be singing: not of both, and of the owner of the voice-print."""
    path = np.array(path).copy()
    quiet = np.minimum(X[:, 0], X[:, 1])
    z = (path == BOTH) & (quiet < MUTE)
    path[z] = np.where(S[z, WOMAN] > S[z, MAN], WOMAN, MAN)
    before = path.copy()
    one = (quiet < ONE_VOICE) | (X[:, 7] > UNISON)
    long = np.array([b - a for a, b in spans])
    cut = [i for i in range(1, len(spans)) if one[i] != one[i - 1] or lines[i] != lines[i - 1] or spans[i][0] - spans[i - 1][1] > BREATH]
    for k in np.split(np.arange(len(spans)), cut):
        if len(k) and one[k[0]] and long[k].sum() >= LEAST:
            m = np.average(like[k][:, 2] + like[k][:, 5], weights=long[k]) / 2
            if abs(m) > CLEAR:
                path[k] = MAN if m > 0 else WOMAN
    # what is left of the same breath goes along, unless the voice-print says otherwise
    lean = like[:, 2] + like[:, 5]
    cut = [i for i in range(1, len(spans)) if lines[i] != lines[i - 1] or spans[i][0] - spans[i - 1][1] > BREATH]
    for k in np.split(np.arange(len(spans)), cut):
        for g in {int(path[i]) for i in k if path[i] != before[i]} - {BOTH}:
            path[k[(before[k] == 1 - g) & ((lean[k] > 0) == (g == MAN))]] = g
    if adlib is not None:
        z = adlib & (path == BOTH) & (X[:, 6] > 0.3) & (X[:, 7] > 0.8 * X[:, 6]) & (np.abs(lean) / 2 > ADLIB_CLEAR)
        path[z] = np.where(lean[z] > 0, MAN, WOMAN)
        # an «oh» of a single voice that the voice-print cannot tell: of whom has the rest of the line
        ln = np.asarray(lines)
        for i in np.flatnonzero(adlib & one & (path != BOTH) & (np.abs(lean) / 2 < ADLIB_CLEAR)):
            n = np.bincount(path[(ln == ln[i]) & ~adlib], minlength=3)
            if n[:2].max() > 0.7 * n.sum() > 0:
                path[i] = int(n[:2].argmax())
    return path


def who_sings(heard: Heard, notes: list, told: dict | None = None) -> tuple[dict, dict, dict]:
    """
    Who sings each word: {(line, word): MAN / WOMAN / BOTH}, how sure it is (0..1), and which of the two is the
    singer 1 of the lyrics. told: {(line, word): 1 / 2 / 3}, what the lyrics themselves say (3 = both).
    """
    model = json.loads(WHO_MODEL.read_text(encoding="utf-8"))
    words = words_of(notes)
    spans = [sp for _, _, sy in words for sp in sy]
    owner = [k for k, (_, _, sy) in enumerate(words) for _ in sy]
    if not spans:
        return {}, {}, {1: MAN, 2: WOMAN}
    X = add_context(np.array([heard.describe(a, b) for a, b in spans]), spans)
    in_line = [words[k][0] for k in owner]
    S = log_posteriors(model["first"], X)
    for _ in range(2):
        now = decode(model["first"], S, spans, in_line)
        like = likeness(heard.prints, now, spans)
        S = log_posteriors(model["second"], np.concatenate([X, like], axis=1))
    L = np.stack([np.bincount(owner, weights=S[:, c], minlength=len(words)) / np.bincount(owner, minlength=len(words)) for c in range(3)], axis=1)
    L -= np.logaddexp.reduce(L, axis=1, keepdims=True)
    told = told or {}
    first = {1: MAN, 2: WOMAN}
    if any(v in (1, 2) for v in told.values()):
        fit = sum((L[k, MAN] - L[k, WOMAN]) * (1 if told.get(w[:2]) == 1 else -1) for k, w in enumerate(words) if told.get(w[:2]) in (1, 2))
        if fit < 0:
            first = {1: WOMAN, 2: MAN}
    P = np.exp(L)
    for k, w in enumerate(words):
        t = told.get(w[:2])
        if t:
            L[k] = -1e3
            L[k, BOTH if t == 3 else first[t]] = 0.0
    path = decode(model["second"], L, [(w[2][0][0], w[2][-1][1]) for w in words], [w[0] for w in words])
    Y = X.copy()
    for i, (a, b) in enumerate(spans):
        if b - a > 0.6:                                     # a held one: without its end, where the next one already sounds
            Y[i, :2] = heard.describe(a, b - 0.15)[:2]
    text = {(x["line"], x["word"]): re.sub(r"\W", "", str(x.get("text", "")).lower()) for x in reversed(notes) if not str(x.get("text", "")).startswith("+")}
    own = one_voice(np.array(path)[owner], S, Y, like, spans, in_line, np.array([text.get(words[k][:2]) in ADLIB for k in owner]))
    for k, w in enumerate(words):
        if not told.get(w[:2]):
            path[k] = int(np.bincount(own[np.array(owner) == k], minlength=3).argmax())
    who = {w[:2]: int(c) for w, c in zip(words, path)}
    sure = {w[:2]: 1.0 if told.get(w[:2]) else float(P[k, c]) for k, (w, c) in enumerate(zip(words, path))}
    if not told:
        solo = next((c for c in path if c != BOTH), MAN)
        first = {1: int(solo), 2: 1 - int(solo)}            # singer A = whoever sings first
    return who, sure, first
