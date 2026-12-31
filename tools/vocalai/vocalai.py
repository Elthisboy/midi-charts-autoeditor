"""
MidiLyricEditor · vocal AI pipeline (experimental).

Creates vocal notes (one flat note per syllable) for a song from its audio and a
lyrics .txt (one line = one phrase).  Runs inside the app's private venv
(%LOCALAPPDATA%\\MidiLyricEditor\\ai\\.venv); the app talks to it through JSON
lines on stdout:

    {"stage": "separate", "pct": 42, "msg": "..."}     progress
    {"done": true, "out": "<path>", ...}                success (last line)
    {"error": "..."}                                    failure (exit code 1)

Sub-commands (each one caches its result in the work dir and skips work that is
already done):

    check                                       environment report
    separate --in song.wav --out vocals.wav     Demucs htdemucs_ft → vocal stem
    pitch    --in vocals.wav --out f0.json      torchcrepe f0 every 10 ms
    align    --in vocals.wav --lyrics l.txt --lang en|es --out align.json
                                                wav2vec2 CTC forced alignment, per character
    notes    --f0 f0.json --align align.json --out vocalai.json
                                                syllables → notes + phrases
    karaoke  --in vocals.wav --lead lead.wav --backing backing.wav
                                                Mel-Band RoFormer karaoke model → lead / backing vocals
    run      --audio song.wav [--is-vocals] --lyrics l.txt --lang en --workdir .mle [--voices 1|2|3]
                                                everything, → workdir/vocalai.json (+ "harmonies" with --voices 2/3)
"""
from __future__ import annotations

import random
import argparse
import re
import hashlib
import json
import math
import os
import sys
import time
import unicodedata
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import verify  # noqa: E402

# ── environment ──────────────────────────────────────────────────────────

def _ai_root() -> Path:
    p = Path(sys.prefix)
    if p.name == ".venv":
        return p.parent
    return Path(os.environ.get("LOCALAPPDATA", str(Path.home()))) / "MidiLyricEditor" / "ai"


AI_ROOT = _ai_root()
os.environ.setdefault("HF_HOME", str(AI_ROOT / "hf"))
os.environ.setdefault("TORCH_HOME", str(AI_ROOT / "torch"))
os.environ.setdefault("HF_HUB_DISABLE_SYMLINKS_WARNING", "1")
os.environ.setdefault("HF_HUB_DISABLE_TELEMETRY", "1")
os.environ.setdefault("TOKENIZERS_PARALLELISM", "false")
os.environ.setdefault("PYTEST_CURRENT_TEST", "vocalai")   # audio-separator: skip the ffmpeg check (we write wav with soundfile)
KARAOKE_MODEL = "mel_band_roformer_karaoke_aufr33_viperx_sdr_10.1956.ckpt"

try:
    sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)  # type: ignore[attr-defined]
    sys.stderr.reconfigure(encoding="utf-8")  # type: ignore[attr-defined]
except Exception:
    pass

VERSION = 1
SR_MODEL = 16000          # pitch + alignment sample rate
HOP_MS = 10               # f0 / energy frame
ALIGN_FRAME_S = 0.02      # wav2vec2 frame (320 samples @ 16 kHz)

ALIGN_MODELS = {
    "en": "facebook/wav2vec2-large-960h-lv60-self",
    "es": "jonatasgrosman/wav2vec2-large-xlsr-53-spanish",
}
PYPHEN_LANG = {"en": "en_US", "es": "es"}


def emit(**kw):
    print(json.dumps(kw, ensure_ascii=False), flush=True)


def progress(stage: str, pct: float, msg: str = ""):
    emit(stage=stage, pct=round(float(pct), 1), msg=msg)


def fail(msg: str, code: int = 1):
    emit(error=msg)
    sys.exit(code)


def file_sig(path: Path) -> str:
    st = path.stat()
    return f"{path.resolve()}|{st.st_size}|{int(st.st_mtime)}"


def text_sig(*parts: str) -> str:
    h = hashlib.sha1()
    for p in parts:
        h.update(p.encode("utf-8"))
        h.update(b"\0")
    return h.hexdigest()


def read_json(path: Path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def write_json(path: Path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False)
    os.replace(tmp, path)


def pick_device(name: str) -> str:
    import torch
    if name == "auto":
        return "cuda" if torch.cuda.is_available() else "cpu"
    if name.startswith("cuda") and not torch.cuda.is_available():
        emit(stage="warn", pct=0, msg="CUDA no disponible: se usa la CPU (lento)")
        return "cpu"
    return name


# ── audio ────────────────────────────────────────────────────────────────

def load_audio(path: Path, sr: int | None, mono: bool):
    """Returns (float32 array [channels, samples] or [samples] if mono, sample rate)."""
    import numpy as np
    import soundfile as sf
    data, file_sr = sf.read(str(path), dtype="float32", always_2d=True)  # (n, ch)
    y = data.T
    if mono:
        y = y.mean(axis=0)
    if sr is not None and file_sr != sr:
        import librosa
        y = librosa.resample(y, orig_sr=file_sr, target_sr=sr)
        file_sr = sr
    return np.ascontiguousarray(y, dtype=np.float32), file_sr


# ── check ────────────────────────────────────────────────────────────────

def cmd_check(_args):
    info = {"python": sys.version.split()[0], "ai_root": str(AI_ROOT), "version": VERSION}
    try:
        import torch
        info["torch"] = torch.__version__
        info["cuda"] = bool(torch.cuda.is_available())
        if info["cuda"]:
            info["gpu"] = torch.cuda.get_device_name(0)
            info["vram_gb"] = round(torch.cuda.get_device_properties(0).total_memory / 2**30, 1)
    except Exception as e:  # pragma: no cover
        info["torch_error"] = str(e)
    missing, reasons = [], {}
    for mod in ("demucs", "torchcrepe", "transformers", "librosa", "soundfile", "pyphen", "mido", "audio_separator", "speechbrain", "pyogg"):
        try:
            __import__(mod)
        except Exception as e:  # noqa: BLE001
            missing.append(mod)
            reasons[mod] = f"{type(e).__name__}: {e}"[:200]
    info["missing"] = missing
    info["reasons"] = reasons
    info["ok"] = not missing and "torch" in info
    emit(done=True, **info)


def cmd_models(args):
    import installer
    store = installer.Store(AI_ROOT)
    if args.install:
        if args.install not in installer.INSTALLS:
            fail(f"Componente desconocido: {args.install}")
        installer.install(store, args.install, progress)
        emit(done=True, id=args.install)
    else:
        emit(done=True, components=installer.check_all(store))


# ── separate (Demucs) ────────────────────────────────────────────────────

OPT_SEP = {"shifts": 2, "overlap": 0.5}


def vocals_only(model):
    """htdemucs_ft is a bag of four models, one per source (one-hot weights): the vocals come from the
    vocals model alone, so running only that one gives the same stem four times faster."""
    w = getattr(model, "weights", None)
    subs = getattr(model, "models", None)
    if not w or not subs or "vocals" not in model.sources:
        return model
    i = model.sources.index("vocals")
    if len(w) != len(subs) or any((float(w[j][i]) != 0.0) != (j == i) for j in range(len(w))) or float(w[i][i]) <= 0:
        return model
    return subs[i]


def separate_uvr(src: Path, out: Path, model_name: str, device: str):
    """The voice with a UVR model (a RoFormer .ckpt through audio-separator, like the karaoke one)."""
    import threading
    import logging
    import soundfile as sf
    progress("separate", 0, "Cargando modelo de separación…")
    from audio_separator.separator import Separator
    model_dir = AI_ROOT / "uvr"
    model_dir.mkdir(parents=True, exist_ok=True)
    out.parent.mkdir(parents=True, exist_ok=True)
    y, sr = load_audio(src, 44100, mono=False)
    src_wav = out.parent / "mix_src.wav"
    sf.write(str(src_wav), y.T, sr, subtype="PCM_16")
    duration = y.shape[-1] / sr
    sep = Separator(log_level=logging.ERROR, model_file_dir=str(model_dir), output_dir=str(out.parent),
                    output_format="WAV", use_soundfile=True, output_single_stem="Vocals")
    verify.separator_model(sep, model_name)
    result = {}

    def job():
        try:
            result["files"] = sep.separate(str(src_wav), custom_output_names={"Vocals": out.stem})
        except Exception as e:  # noqa: BLE001
            result["error"] = e

    th = threading.Thread(target=job, daemon=True)
    t0 = time.time()
    th.start()
    expected = max(20.0, duration * 0.45)
    while th.is_alive():
        th.join(2.0)
        pct = min(92.0, 5 + 87 * (time.time() - t0) / expected)
        progress("separate", pct, f"Separando la voz… ({int(time.time() - t0)} s)")
    if "error" in result:
        raise result["error"]
    if not out.exists():
        raise RuntimeError(f"El separador no dejó la voz esperada: {result.get('files')}")
    try:
        src_wav.unlink()
    except OSError:
        pass
    progress("separate", 100, "Voz separada")
    del sep
    import torch
    if device.startswith("cuda"):
        torch.cuda.empty_cache()


def separate(src: Path, out: Path, model_name: str, device: str):
    if model_name.endswith(".ckpt"):
        return separate_uvr(src, out, model_name, device)
    import numpy as np
    import torch
    import soundfile as sf
    progress("separate", 0, "Cargando modelo de separación…")
    from demucs.pretrained import get_model
    from demucs.apply import apply_model

    verify.demucs_weights(model_name)
    model = vocals_only(get_model(model_name))
    model.to(device)
    model.eval()
    sr = model.samplerate
    y, _ = load_audio(src, sr, mono=False)
    if y.shape[0] == 1:
        y = np.repeat(y, 2, axis=0)
    elif y.shape[0] > 2:
        y = y[:2]
    wav = torch.from_numpy(y)
    ref = wav.mean(0)
    mean, std = ref.mean(), ref.std() + 1e-8
    wav = (wav - mean) / std

    vocals_idx = model.sources.index("vocals")
    total = wav.shape[1]
    chunk = int(sr * 60)
    overlap = int(sr * 4)
    out_buf = torch.zeros(2, total)
    weight = torch.zeros(total)
    pos = 0
    n_chunks = max(1, math.ceil((total - overlap) / (chunk - overlap)))
    done = 0
    while pos < total:
        a = pos
        b = min(total, pos + chunk)
        seg = wav[:, a:b]
        random.seed(pos)                                    # its random shift: the same song gives the same result
        with torch.inference_mode():
            src_out = apply_model(model, seg[None], device=device, shifts=OPT_SEP["shifts"], split=True,
                                  overlap=OPT_SEP["overlap"], progress=False)[0]
        v = src_out[vocals_idx].cpu()
        n = b - a
        w = torch.ones(n)
        fade = min(overlap, n)
        if a > 0:
            w[:fade] = torch.linspace(0, 1, fade)
        if b < total:
            w[n - fade:] = torch.linspace(1, 0, fade)
        out_buf[:, a:b] += v * w
        weight[a:b] += w
        done += 1
        progress("separate", 5 + 90 * done / n_chunks, f"Separando la voz… {done}/{n_chunks}")
        if b >= total:
            break
        pos = b - overlap
    out_buf /= weight.clamp(min=1e-6)
    out_buf = out_buf * std + mean
    out.parent.mkdir(parents=True, exist_ok=True)
    sf.write(str(out), out_buf.numpy().T, sr, subtype="PCM_16")
    progress("separate", 100, "Voz separada")
    del model
    if device.startswith("cuda"):
        torch.cuda.empty_cache()


def cmd_separate(args):
    src, out = Path(args.inp), Path(args.out)
    manifest = out.with_suffix(".json")
    sig = f"{file_sig(src)}|{args.model}"
    if out.exists() and manifest.exists() and read_json(manifest).get("sig") == sig:
        progress("separate", 100, "Voz ya separada (caché)")
        return
    separate(src, out, args.model, pick_device(args.device))
    write_json(manifest, {"sig": sig, "model": args.model})


# ── second voice inside the backing (harmonic salience) ──────────────────

def pitch_second_voice(src: Path, f0_first: dict, out: Path):
    """
    A second pitch track for a stem that holds two voices at once: per frame, the strongest
    harmonic-salience peak at least 2.5 semitones away from the first voice (and not its
    octave). Confidence = its salience relative to the first voice's.
    """
    import numpy as np
    import librosa
    progress("pitch", 0, "Buscando una segunda voz en los coros…")
    y, sr = load_audio(src, SR_MODEL, mono=True)
    hop = int(SR_MODEL * HOP_MS / 1000)
    S = np.abs(librosa.stft(y, n_fft=2048, hop_length=hop, win_length=1024))
    freqs = librosa.fft_frequencies(sr=SR_MODEL, n_fft=2048)
    sal = librosa.salience(S, freqs=freqs, harmonics=[1, 2, 3, 4, 5, 6], weights=[1.0, 0.8, 0.6, 0.5, 0.4, 0.3], fill_value=0)
    midis = np.arange(MIDI_LO, MIDI_HI + 0.01, 0.1)
    idx = np.clip(np.searchsorted(freqs, 440 * 2 ** ((midis - 69) / 12)), 0, len(freqs) - 1)
    salm = sal[idx, :]
    hz1 = np.asarray(f0_first["hz"], dtype=np.float64)
    n = min(len(hz1), salm.shape[1])
    m1 = np.where(hz1[:n] > 0, 69 + 12 * np.log2(np.maximum(hz1[:n], 1e-6) / 440.0), np.nan)
    hz2 = np.zeros(n)
    conf = np.zeros(n)
    for t in range(n):
        col = salm[:, t]
        if col.max() <= 0:
            continue
        mask = np.ones(len(midis), dtype=bool)
        if not np.isnan(m1[t]):
            for d in (0, 12, -12, 24):
                mask &= np.abs(midis - (m1[t] + d)) > (2.5 if d == 0 else 0.8)
        c = np.where(mask, col, 0)
        k = int(np.argmax(c))
        if c[k] <= 0:
            continue
        ref = col[int(np.argmin(np.abs(midis - m1[t])))] if not np.isnan(m1[t]) else col.max()
        hz2[t] = 440 * 2 ** ((midis[k] - 69) / 12)
        conf[t] = min(1.0, c[k] / max(ref, 1e-9))
    data = {
        "version": VERSION, "hop_ms": HOP_MS, "n": n, "model": "salience-2nd", "peak_db": f0_first.get("peak_db", 0.0),
        "hz": [round(float(v), 2) for v in hz2],
        "conf": [round(float(v), 3) for v in conf],
        "db": f0_first["db"][:n],
    }
    write_json(out, data)
    progress("pitch", 100, "Segunda voz de los coros estimada")
    return data



# ── polyphonic harmonies (Basic Pitch on the backing stem) ────────────────────────────────────
try:
    import numpy as np
except ImportError:      # reported by the check command
    np = None

POLY_FPS = 22050 / (36164 / 142.0)   # Basic Pitch frame rate: 142 kept frames per 36164-sample hop (86.58, not 86)
POLY_MIDI0 = 21              # bin 0 = A0
VOICE_LO, VOICE_HI = 40, 84  # E2–C6: what a backing singer can be (bass / instrument leakage sits below)

H2 = {   # syllable harmonies: V2 / V3 sing the lead's syllables with the backing's pitch
    "cover": 0.35,       # fraction of the lead syllable where the backing must sound
    "tol": 0.06,         # activity window slack around the syllable (s)
    "p_min": 0.12,       # posteriorgram mass below this is noise
    "peak_rel": 0.3,     # a candidate needs ≥ this × the strongest candidate
    "present": 0.35,     # fraction of frames where the candidate is really there
    "unison_st": 1,      # candidates this close to the lead are leakage…
    "unison_keep": 0.8,  # …unless present this much of the time with nothing else
    "phrase_fix": True,  # snap outliers / weak notes to the phrase's interval
    "outlier_st": 5,
    "weak": 0.4,
    "crepe_w": 0.5,      # weight of CREPE's own (monophonic) estimate as an extra candidate
    "third_min": 0.4,    # a third voice needs a second candidate this present
    "indep": True,       # phrases whose interval against the lead wanders are independent lines (own notes, no words)
    "indep_share": 0.5,  # share of the phrase's notes on the dominant interval below which it is independent
    "unison_over": 15.0, # a candidate at the lead's pitch is real only this far above the leakage floor (dB)…
    "unison_duet_over": 8.0,  # …or this far when two singers are declared
    "poly_extra": True,  # backing-only stretches from the polyphonic tracks (else CREPE)
    "blank_join": 0.06,  # wordless notes of one pitch closer than this become one note (s)
    "blank_min": 0.06,    # shorter wordless notes are noise (s)
}


def poly_pitch(wav: Path, cache: Path | None = None, want_onset: bool = False):
    """Basic Pitch note posteriorgram [frames, 88] (probabilities) — and the onset one — cached as .npz."""
    if cache is not None and cache.exists():
        z = np.load(cache)
        if not want_onset:
            return z["note"].astype(np.float32)
        if "onset" in z:
            return z["note"].astype(np.float32), z["onset"].astype(np.float32)
    from basic_pitch.inference import run_inference, Model
    from basic_pitch import ICASSP_2022_MODEL_PATH
    out = run_inference(str(wav), Model(ICASSP_2022_MODEL_PATH))
    note = np.asarray(out["note"], dtype=np.float32)
    onset = np.asarray(out["onset"], dtype=np.float32)
    if cache is not None:
        np.savez_compressed(cache, note=note.astype(np.float16), onset=onset.astype(np.float16))
    return (note, onset) if want_onset else note


def _candidates(note: np.ndarray, a_s: float, b_s: float, p: dict):
    """Pitch candidates inside [a_s, b_s]: [(midi, weight, present)] sorted by weight."""
    a = int(round((a_s + 0.03) * POLY_FPS)); b = int(round((b_s - 0.01) * POLY_FPS))
    a = max(0, min(a, note.shape[0] - 1)); b = max(a + 1, min(b, note.shape[0]))
    seg = note[a:b]                                   # [T, 88]
    if seg.shape[0] < 2:
        return []
    mass = np.where(seg >= p["p_min"], seg, 0.0)
    hist = mass.sum(axis=0)                           # per bin
    if hist.max() <= 0:
        return []
    # merge neighbouring bins: a voice spreads over ±1 bin; take local maxima
    cands = []
    for k in range(VOICE_LO - POLY_MIDI0, VOICE_HI - POLY_MIDI0 + 1):      # singing range only
        if hist[k] <= 0:
            continue
        if (k > 0 and hist[k - 1] > hist[k]) or (k < 87 and hist[k + 1] >= hist[k]):
            continue
        w = hist[max(0, k - 1):k + 2].sum()
        present = float((seg[:, max(0, k - 1):k + 2].max(axis=1) >= 0.2).mean())
        cands.append((POLY_MIDI0 + k, float(w), present))
    if not cands:
        return []
    # an octave (or octave + fifth) above a stronger candidate is its harmonic
    cands = [c for c in cands if not any(abs(c[0] - c2[0] - d) <= 1 and c[1] < p.get("ghost", 0.9) * c2[1]
                                         for c2 in cands for d in (12, 19, 24))]
    wmax = max(c[1] for c in cands)
    cands = [c for c in cands if c[1] >= p["peak_rel"] * wmax]
    cands.sort(key=lambda c: -c[1])
    return cands


def _fold(p_midi: int) -> int:
    while p_midi < MIDI_LO:
        p_midi += 12
    while p_midi > MIDI_HI:
        p_midi -= 12
    return p_midi


H3T = {
    "p_peak": 0.3,        # posteriorgram probability that counts as a voice
    "db": -28.0,          # backing level (dB re. the louder stem's peak) that counts as singing
    "unison_db": -12.0,   # a peak at the lead's pitch is real only this loud (else leakage)…
    "unison_duet": -24.0, # …or this loud when the arrangement says two singers
    "smooth": 5,          # median filter (frames)
    "split_st": 1.5,      # pitch step that starts a new note
    "gap": 5,             # frames of silence that end a note
    "min_len": 7,         # frames (≈ 80 ms)
    "match": 0.08,        # a note starting this close to a lead syllable sings it (s)
    "parallel": 0.5,      # phrase share of matched syllables → split held notes at syllables
    "outlier_st": 5,
    "weak": 0.4,
    "third_st": 2,        # the lower voice must be this far under the upper one
    "ghost": 0.9,         # an octave above a peak counts only if at least this strong relative to it
    "rest_p": 0.2,        # emission of the "not singing" state
    "switch": 1.5,        # cost of starting / stopping a note path
    "jump": 0.25,         # cost per semitone of a pitch jump inside a path
    "cover": 0.3,         # syllable share the voice must cover to get its words
    "p_min": 0.12, "peak_rel": 0.3, "present": 0.35, "crepe_w": 0.0, "unison_st": 1, "unison_keep": 2.0, "third_min": 0.4,
}


def _peaks(row, p, lead_m, allow_unison):
    """Pitch peaks of one frame: [(midi, prob)] without the lead's leakage and without octave ghosts."""
    peaks = []
    for k in range(VOICE_LO - POLY_MIDI0, VOICE_HI - POLY_MIDI0 + 1):
        v = row[k]
        if v < p["p_peak"]:
            continue
        if (k > 0 and row[k - 1] > v) or (k < 87 and row[k + 1] >= v):
            continue
        m = POLY_MIDI0 + k
        if lead_m is not None and abs(m - lead_m) <= 1 and not allow_unison:
            continue
        peaks.append((m, float(v)))
    # a peak an octave (or octave + fifth) above a stronger one is its harmonic
    keep = []
    for m, v in peaks:
        ghost = any(abs(m - m2 - d) <= 1 and v < p["ghost"] * v2 for m2, v2 in peaks for d in (12, 19, 24))
        if not ghost:
            keep.append((m, v))
    return keep


def _viterbi(cands, p):
    """The strongest continuous pitch path through per-frame candidates; NaN where it rests."""
    T = len(cands)
    track = np.full(T, np.nan)
    if T == 0:
        return track
    rest = np.log(p["rest_p"])
    prev_scores, prev_back = None, []
    scores = []      # per frame: list of (score, backpointer) for states 0..len(cands)-1 and the rest state last
    for t in range(T):
        states = cands[t] + [None]
        cur = []
        for i, st in enumerate(states):
            emit = np.log(st[1]) if st is not None else rest
            if t == 0:
                cur.append((emit, -1))
                continue
            best, bp = -1e18, -1
            for j, (ps, _) in enumerate(scores[-1]):
                pst = prev_states[j]
                if st is None or pst is None:
                    trans = 0.0 if (st is None) == (pst is None) else -p["switch"]
                else:
                    d = abs(st[0] - pst[0])
                    trans = 0.0 if d <= 1 else -p["jump"] * d
                if ps + trans > best:
                    best, bp = ps + trans, j
            cur.append((best + emit, bp))
        scores.append(cur)
        prev_states = states
    # backtrack
    i = int(np.argmax([sc for sc, _ in scores[-1]]))
    for t in range(T - 1, -1, -1):
        states = cands[t] + [None]
        st = states[i]
        track[t] = st[0] if st is not None else np.nan
        i = scores[t][i][1]
    return track


def _tracks(post, lead_midi_of, level_of, allow_unison_of, p, two: bool):
    """Per frame: (upper, lower) pitch of the backing, NaN when silent: the two strongest continuous
    pitch paths, the higher one first (the strongest alone when one voice is asked for)."""
    T = post.shape[0]
    cands = []
    for t in range(T):
        if level_of(t) < p["db"]:
            cands.append([])
            continue
        cands.append(_peaks(post[t], p, lead_midi_of(t), allow_unison_of(t)))
    t1 = _viterbi(cands, p)
    if not two:
        return t1, np.full(T, np.nan)
    rest = []
    for t in range(T):
        rest.append([c for c in cands[t] if np.isnan(t1[t]) or abs(c[0] - t1[t]) >= p["third_st"]])
    t2 = _viterbi(rest, p)
    hi = np.where(np.isnan(t2), t1, np.where(np.isnan(t1), t2, np.maximum(t1, t2)))
    lo = np.where(np.isnan(t1) | np.isnan(t2), np.nan, np.minimum(t1, t2))
    return hi, lo


def _median(track, k):
    out = track.copy()
    h = k // 2
    for t in range(len(track)):
        w = track[max(0, t - h):t + h + 1]
        w = w[~np.isnan(w)]
        out[t] = np.median(w) if len(w) >= (h + 1) else np.nan
    return out


def _segments(track, p):
    """[(start_frame, end_frame_excl, midi)] stretches of stable pitch."""
    segs = []
    T = len(track)
    t = 0
    while t < T:
        if np.isnan(track[t]):
            t += 1
            continue
        s = t; vals = [track[t]]; last = t
        u = t + 1
        while u < T:
            if np.isnan(track[u]):
                if u - last > p["gap"]:
                    break
                u += 1
                continue
            if abs(track[u] - np.median(vals[-6:])) >= p["split_st"]:
                break
            vals.append(track[u]); last = u
            u += 1
        if last - s + 1 >= p["min_len"]:
            segs.append((s, last + 1, int(round(float(np.median(vals))))))
        t = max(u, last + 1)
    return segs


def build_harmony_poly(f0_lead: dict, f0_back: dict, notes: list, note_post: np.ndarray, voices_out: int = 1, p: dict | None = None,
                   duet: bool = False):
    """
    → ([V2 notes, (V3 notes)], coverage). Each voice: the lead syllables where the backing sings, with
    the backing's pitch (highest voice → V2, lowest → V3), plus textless notes where only the backing sings.
    """
    p = {**H2, **(p or {})}
    hop_s = f0_back["hop_ms"] / 1000.0
    hz = np.asarray(f0_back["hz"], dtype=np.float64)
    conf = np.asarray(f0_back["conf"], dtype=np.float64)
    db = np.asarray(f0_back["db"], dtype=np.float64)
    n = len(hz)
    lead_peak_ratio = f0_back.get("peak_db", 0.0) - f0_lead.get("peak_db", 0.0)
    db_rel = db + min(0.0, lead_peak_ratio)
    active_c = (db_rel >= HARM["db"]) & (conf >= HARM["conf"]) & (hz > 0)
    # polyphonic activity: some pitch clearly present in the posteriorgram
    post_max = note_post.max(axis=1)
    t_c = np.arange(n) * hop_s
    idx = np.clip((t_c * POLY_FPS).astype(int), 0, note_post.shape[0] - 1)
    active_p = (post_max[idx] >= 0.3) & (db_rel >= HARM["db"])
    active = active_c | active_p
    midi_c = np.where(hz > 0, 69 + 12 * np.log2(np.maximum(hz, 1e-6) / 440.0), np.nan)

    def fr(t):
        return int(min(max(0, round(t / hop_s)), n - 1))

    # separation leakage floor: the quietest fifth of the lead syllables in the backing stem
    lv = []
    for x in notes:
        if x["text"] == "+":
            continue
        a0, b0 = fr(x["start"]), fr(x["end"])
        if b0 > a0:
            lv.append(float(np.median(db_rel[a0:b0 + 1])))
    floor = float(np.percentile(lv, 20)) if lv else -60.0
    unison_db = float(np.clip(floor + (p["unison_duet_over"] if duet else p["unison_over"]), -40.0, -10.0))

    raw = []      # per lead note: dict with candidates
    covered = np.zeros(n, dtype=bool)
    for x in notes:
        if x["text"] == "+":
            continue
        a, b = fr(x["start"]), fr(x["end"])
        covered[a:b + 1] = True
        aa, bb = fr(x["start"] - p["tol"]), fr(x["end"] + p["tol"])
        frac = float(active[aa:bb + 1].mean()) if bb >= aa else 0.0
        if frac < p["cover"]:
            continue
        cands = _candidates(note_post, x["start"], x["end"], p)
        # CREPE's monophonic estimate as one more candidate
        sel = active_c[a:b + 1] & ~np.isnan(midi_c[a:b + 1])
        if sel.any():
            m = int(round(float(np.median(midi_c[a:b + 1][sel]))))
            w = p["crepe_w"] * (max(c[1] for c in cands) if cands else 1.0)
            merged = False
            for k, c in enumerate(cands):
                if abs(c[0] - m) <= 1:
                    cands[k] = (c[0], c[1] + w, max(c[2], float(sel.mean())))
                    merged = True
                    break
            if not merged:
                cands.append((m, w, float(sel.mean())))
        # unison with the lead is separation leakage unless the backing is really loud there
        lead_p = x["midi"]
        lvl = float(np.median(db_rel[a:b + 1])) if b >= a else -99.0
        unison_ok = lvl >= unison_db
        strong = [c for c in cands if (abs(c[0] - lead_p) > p["unison_st"] or unison_ok) and c[2] >= p["present"]]
        if not strong:
            continue
        strong.sort(key=lambda c: -c[1])
        raw.append({"note": x, "cands": strong, "frac": frac})

    # voice choice: V2 = the strongest candidate (highest when a third voice is asked for), V3 = the lowest other
    for r in raw:
        cands = r["cands"]
        if voices_out >= 2:
            good = [c for c in cands if c[1] >= p["third_min"] * cands[0][1] and c[2] >= p["present"]]
            if len(good) >= 2:
                hi = max(good, key=lambda c: c[0]); lo = min(good, key=lambda c: c[0])
                r["v"] = [hi, lo]
            else:
                r["v"] = [cands[0], None]
        else:
            r["v"] = [cands[0]]

    # phrase interval: snap weak notes and outliers to the interval the phrase keeps against the lead
    if p["phrase_fix"]:
        for vi in range(voices_out):
            by_line = {}
            for r in raw:
                if r["v"][vi] is not None:
                    by_line.setdefault(r["note"]["line"], []).append(r)
            for line, rs in by_line.items():
                ds = [r["v"][vi][0] - r["note"]["midi"] for r in rs]
                if len(ds) < 3:
                    continue
                # dominant interval (mod 12 ignored: octaves matter for the chart), bucket ±1
                best, best_n = None, 0
                for d in set(ds):
                    cnt = sum(1 for e in ds if abs(e - d) <= 1)
                    if cnt > best_n:
                        best, best_n = d, cnt
                if best is None or best_n < max(3, 0.4 * len(ds)):
                    continue
                wmax = max(r["v"][vi][1] for r in rs)
                for r in rs:
                    c = r["v"][vi]
                    d = c[0] - r["note"]["midi"]
                    weak = c[1] < p["weak"] * wmax
                    outlier = abs(d - best) >= p["outlier_st"]
                    if not (weak or outlier):
                        continue
                    target = r["note"]["midi"] + best
                    # a candidate near the target wins; an octave slip is folded; else the target itself
                    near = [cc for cc in r["cands"] if abs(cc[0] - target) <= 2]
                    if near:
                        r["v"][vi] = max(near, key=lambda cc: cc[1])
                    elif abs((d - best) % 12) <= 1 or abs((d - best) % 12) >= 11:
                        r["v"][vi] = (target, c[1], c[2])
                    elif weak:
                        r["v"][vi] = (target, c[1], c[2])

    # independent lines: the phrase's interval against the lead wanders (a held "Ah", a counter-line)
    # → the voice's own notes from the polyphonic tracks, without words
    indep_lines = set()
    if p["indep"]:
        by_line = {}
        for r in raw:
            if r["v"][0] is not None:
                by_line.setdefault(r["note"]["line"], []).append(r["v"][0][0] - r["note"]["midi"])
        for line, ds in by_line.items():
            if len(ds) < 4:
                continue
            best_n = max(sum(1 for e in ds if abs(e - d) <= 1) for d in set(ds))
            if best_n < p["indep_share"] * len(ds):
                indep_lines.add(line)
    line_span = {}
    for x in notes:
        if x["text"] == "+":
            continue
        sp = line_span.setdefault(x["line"], [x["start"], x["end"]])
        sp[0] = min(sp[0], x["start"]); sp[1] = max(sp[1], x["end"])
    hz_l = np.asarray(f0_lead["hz"], dtype=np.float64)
    conf_l = np.asarray(f0_lead["conf"], dtype=np.float64)
    midi_l = np.where((hz_l > 0) & (conf_l >= 0.4), 69 + 12 * np.log2(np.maximum(hz_l, 1e-6) / 440.0), np.nan)
    def cf(t):
        return int(min(n - 1, max(0, round(t / POLY_FPS / hop_s))))

    def level_of(t):
        c = cf(t); return float(db_rel[max(0, c - 1):c + 2].max())

    def lead_midi_of(t):
        v = midi_l[cf(t)]; return None if np.isnan(v) else float(v)

    p3 = {**H3T, "db": HARM["db"]}
    hi_tr, lo_tr = _tracks(note_post, lead_midi_of, level_of, lambda t: level_of(t) >= unison_db, p3, two=voices_out >= 2)
    tracks = [hi_tr] + ([lo_tr] if voices_out >= 2 else [])
    track_segs = [_segments(_median(tr, p3["smooth"]), p3) for tr in tracks]

    voices = []
    for vi in range(voices_out):
        out = []
        for r in raw:
            c = r["v"][vi]
            if c is None or r["note"]["line"] in indep_lines:
                continue
            x = r["note"]
            pm = _fold(int(c[0]))
            out.append({"start": x["start"], "end": x["end"], "midi": pm, "text": x["text"], "line": x["line"],
                        "word": x["word"], "conf": round(min(1.0, c[2]), 2), "score": 0.0,
                        "review": "" if abs(pm - x["midi"]) >= 1 else "unísono"})
        for line in indep_lines:
            a_s, b_s = line_span[line][0] - 0.1, line_span[line][1] + 0.1
            for (sa, sb, sm) in track_segs[vi]:
                ts, te = sa / POLY_FPS, sb / POLY_FPS
                if te <= a_s or ts >= b_s:
                    continue
                out.append({"start": round(max(ts, a_s), 3), "end": round(min(te, b_s), 3), "midi": _fold(int(sm)), "text": "",
                            "line": -1, "word": -1, "conf": 0.8, "score": 0.0, "review": "sin letra"})
        voices.append(out)

    # backing-only stretches → textless notes (the polyphonic tracks, else CREPE's stable levels)
    extra = active & ~covered
    for line in indep_lines:
        extra[fr(line_span[line][0]):fr(line_span[line][1]) + 1] = False
    if p["poly_extra"]:
        for vi in range(voices_out):
            for (sa, sb, sm) in track_segs[vi]:
                ts, te = sa / POLY_FPS, sb / POLY_FPS
                sel = extra[fr(ts):fr(te) + 1]
                if len(sel) == 0 or sel.mean() < 0.6:
                    continue
                voices[vi].append({"start": round(ts, 3), "end": round(te, 3), "midi": _fold(int(sm)), "text": "",
                                   "line": -1, "word": -1, "conf": 0.8, "score": 0.0, "review": "sin letra"})
        extra[:] = False
    gap_max = int(round(HARM["gap"] / hop_s))
    out = voices[0]
    i = 0
    while i < n:
        if not extra[i]:
            i += 1
            continue
        j = i; gap = 0; last = i
        while j < n and gap <= gap_max:
            if extra[j]:
                last = j; gap = 0
            else:
                gap += 1
            j += 1
        if (last - i + 1) * hop_s >= HARM["min_extra"]:
            segs = [sg for sg in pitch_segments(midi_c, active_c, i, last, hop_s) if sg[2] is not None]
            for sa, sb, sm in segs:
                if (sb - sa) * hop_s < 0.1:
                    continue
                out.append({"start": round(sa * hop_s, 3), "end": round(sb * hop_s, 3), "midi": _fold(int(round(sm))), "text": "",
                            "line": -1, "word": -1, "conf": round(float(np.mean(conf[sa:sb])), 2), "score": 0.0,
                            "review": "sin letra"})
        i = last + 1
    for out in voices:
        out.sort(key=lambda x: x["start"])
        # wordless notes: join same-pitch neighbours across short gaps, drop the tiny ones
        merged = []
        for o in out:
            prev = merged[-1] if merged else None
            if (prev is not None and not o["text"] and not prev["text"] and o["midi"] == prev["midi"]
                    and o["start"] - prev["end"] <= p["blank_join"]):
                prev["end"] = max(prev["end"], o["end"])
                continue
            merged.append(o)
        out[:] = [o for o in merged if o["text"] or o["end"] - o["start"] >= p["blank_min"]]
        for k in range(1, len(out)):
            if out[k]["start"] <= out[k - 1]["start"]:
                out[k]["start"] = round(out[k - 1]["start"] + 0.02, 3)
            if out[k]["start"] < out[k - 1]["end"]:
                out[k - 1]["end"] = out[k]["start"]
            if out[k]["end"] < out[k]["start"] + 0.02:
                out[k]["end"] = round(out[k]["start"] + 0.02, 3)
    return voices, float(active.mean())


POLY_VERSION = 1


def pitch_from_f0(notes_: list, f0_src: dict):
    """The notes' pitch from another stem's pitch track (median of its confident frames inside the note)."""
    import numpy as np
    hop_s = f0_src["hop_ms"] / 1000.0
    hz = np.asarray(f0_src["hz"], dtype=np.float64)
    conf = np.asarray(f0_src["conf"], dtype=np.float64)
    midi = np.where(hz > 0, 69 + 12 * np.log2(np.maximum(hz, 1e-6) / 440.0), np.nan)
    n = len(hz)
    for w in notes_:
        a = int(min(n - 1, max(0, round((w["start"] + 0.03) / hop_s))))
        b = int(min(n, max(a + 1, round(w["end"] / hop_s))))
        sel = (conf[a:b] >= 0.4) & ~np.isnan(midi[a:b])
        if sel.sum() < 2:
            continue
        w["midi"] = _fold(int(round(float(np.median(midi[a:b][sel])))))


def repitch_by_stem(written: list, f0_lead: dict, f0_back: dict, margin_db: float = 6.0):
    """Notes pitched on the lead stem take the backing stem's pitch where the backing is the louder
    one during the note (the second singer of a duet singing over the first: the karaoke split put
    them in the backing)."""
    import numpy as np
    hop_s = f0_lead["hop_ms"] / 1000.0
    db_l = np.asarray(f0_lead["db"], dtype=np.float64) + f0_lead.get("peak_db", 0.0)     # absolute levels
    db_b = np.asarray(f0_back["db"], dtype=np.float64) + f0_back.get("peak_db", 0.0)
    hz_b = np.asarray(f0_back["hz"], dtype=np.float64)
    conf_b = np.asarray(f0_back["conf"], dtype=np.float64)
    midi_b = np.where(hz_b > 0, 69 + 12 * np.log2(np.maximum(hz_b, 1e-6) / 440.0), np.nan)
    n = min(len(db_l), len(db_b))
    for w in written:
        a = int(min(n - 1, max(0, round((w["start"] + 0.03) / hop_s))))
        b = int(min(n, max(a + 1, round(w["end"] / hop_s))))
        if b - a < 2:
            continue
        if float(np.median(db_b[a:b])) < float(np.median(db_l[a:b])) - margin_db:
            continue                                 # the lead stem is clearly the one singing
        sel = (conf_b[a:b] >= 0.5) & ~np.isnan(midi_b[a:b])
        if sel.sum() < max(2, (b - a) // 3):
            continue
        w["midi"] = _fold(int(round(float(np.median(midi_b[a:b][sel])))))


def repitch_with_poly(written: list, poly, lead_notes: list, upper: bool = True):
    """Marked words ((…) [ ] { }) take their pitch from the polyphonic analysis of the backing: the
    strongest voice that is not the lead's own pitch there (the lowest strong one for the third
    voice); CREPE's estimate stays when the analysis hears nothing or disagrees wildly."""
    import numpy as np
    starts = np.array([x["start"] for x in lead_notes]) if lead_notes else np.zeros(0)
    for w in written:
        if w["text"] == "+":
            continue
        a, b = w["start"], w["end"]
        if b - a < 0.15:                       # a tiny syllable: look at a little more context
            mid = (a + b) / 2
            a, b = mid - 0.08, mid + 0.08
        cands = _candidates(poly, a, b, H2)
        if not cands:
            continue
        lead_p = None
        if len(starts):
            k = int(np.searchsorted(starts, w["start"] + 0.001)) - 1
            if k >= 0 and lead_notes[k]["end"] > w["start"] + 0.03 and lead_notes[k]["text"] != "+":
                lead_p = lead_notes[k]["midi"]
        others = [c for c in cands if lead_p is None or abs(c[0] - lead_p) > 1]
        pick = others or cands
        good = [c for c in pick if c[1] >= 0.6 * pick[0][1] and c[2] >= 0.35]
        if not good:
            continue
        c = pick[0] if upper or len(good) < 2 else min(good, key=lambda c: c[0])
        if abs(c[0] - w["midi"]) > 9 and c[2] < 0.6:
            continue
        w["midi"] = _fold(int(c[0]))


# ── karaoke (lead / backing vocals) ──────────────────────────────────────

def karaoke(src: Path, lead: Path, backing: Path, model: str, device: str):
    """Splits a vocal stem into the lead singer and the backing vocals (UVR karaoke model)."""
    import threading
    import numpy as np
    import soundfile as sf
    progress("karaoke", 0, "Cargando modelo de voz principal / coros…")
    import logging
    from audio_separator.separator import Separator

    model_dir = AI_ROOT / "uvr"
    model_dir.mkdir(parents=True, exist_ok=True)
    work = lead.parent
    work.mkdir(parents=True, exist_ok=True)
    # the separator writes wav with the input's subtype: feed it PCM wav
    y, sr = sf.read(str(src), dtype="float32", always_2d=True)
    src_wav = work / "vocals_src.wav"
    sf.write(str(src_wav), y, sr, subtype="PCM_16")
    duration = len(y) / sr

    sep = Separator(log_level=logging.ERROR, model_file_dir=str(model_dir), output_dir=str(work),
                    output_format="WAV", use_soundfile=True)
    verify.separator_model(sep, model)
    result = {}

    def job():
        try:
            result["files"] = sep.separate(str(src_wav), custom_output_names={"Vocals": lead.stem, "Instrumental": backing.stem})
        except Exception as e:  # noqa: BLE001
            result["error"] = e

    th = threading.Thread(target=job, daemon=True)
    t0 = time.time()
    th.start()
    expected = max(20.0, duration * 0.45)   # RTX 3060 Ti: ≈ 0.4× real time
    while th.is_alive():
        th.join(2.0)
        pct = min(92.0, 5 + 87 * (time.time() - t0) / expected)
        progress("karaoke", pct, f"Separando voz principal y coros… ({int(time.time() - t0)} s)")
    if "error" in result:
        raise result["error"]
    if not lead.exists() or not backing.exists():
        raise RuntimeError(f"El modelo de karaoke no dejó los archivos esperados: {result.get('files')}")
    try:
        src_wav.unlink()
    except OSError:
        pass
    progress("karaoke", 100, "Voz principal y coros separados")
    del sep
    import torch
    if device.startswith("cuda"):
        torch.cuda.empty_cache()


def cmd_karaoke(args):
    src, lead, backing = Path(args.inp), Path(args.lead), Path(args.backing)
    manifest = lead.with_suffix(".json")
    sig = f"{file_sig(src)}|{args.model}"
    if lead.exists() and backing.exists() and manifest.exists() and read_json(manifest).get("sig") == sig:
        progress("karaoke", 100, "Voz principal y coros ya separados (caché)")
        return
    karaoke(src, lead, backing, args.model, pick_device(args.device))
    write_json(manifest, {"sig": sig, "model": args.model})


# ── pitch (torchcrepe) ───────────────────────────────────────────────────

def pitch(src: Path, out: Path, device: str, model: str = "full"):
    import numpy as np
    import torch
    import torchcrepe
    progress("pitch", 0, "Cargando audio…")
    y, sr = load_audio(src, SR_MODEL, mono=True)
    hop = int(SR_MODEL * HOP_MS / 1000)
    audio = torch.from_numpy(y)[None]
    progress("pitch", 10, "Detectando el tono…")
    if model == "rmvpe":
        # RMVPE reads the voice through what the separation left of the band; its salience is the confidence
        from rmvpe import RmvpePitch, ensure_weights
        weights = ensure_weights(Path(os.environ.get("MLE_RMVPE_DIR") or (AI_ROOT / "rmvpe")))
        f0, pd = RmvpePitch(weights, device).predict(y)
        f0 = np.where(f0 > 0, f0, np.nan)
        f0 = np.nan_to_num(f0, nan=0.0)
    else:
        f0, pd = torchcrepe.predict(audio, SR_MODEL, hop, fmin=50.0, fmax=1200.0, model=model,
                                    return_periodicity=True, batch_size=1024, device=device,
                                    decoder=torchcrepe.decode.viterbi)
        pd = torchcrepe.filter.median(pd, 3)
        f0 = torchcrepe.filter.mean(f0, 3)
        f0 = f0[0].cpu().numpy().astype(np.float64)
        pd = pd[0].cpu().numpy().astype(np.float64)
    # RMS energy per frame (dB re. peak)
    n = len(f0)
    pad = np.pad(y, (hop, hop))
    rms = np.empty(n)
    win = hop * 3
    for i in range(n):
        s = i * hop
        seg = pad[s:s + win]
        rms[i] = math.sqrt(float(np.mean(seg * seg)) + 1e-12)
    db = 20 * np.log10(rms + 1e-9)
    peak_db = float(db.max())
    db -= peak_db
    data = {
        "version": VERSION, "hop_ms": HOP_MS, "n": n, "model": "rmvpe" if model == "rmvpe" else f"torchcrepe-{model}", "peak_db": round(peak_db, 2),
        "hz": [round(float(v), 2) for v in f0],
        "conf": [round(float(v), 3) for v in pd],
        "db": [round(float(v), 1) for v in db],
    }
    write_json(out, data)
    progress("pitch", 100, "Tono detectado")
    if device.startswith("cuda"):
        torch.cuda.empty_cache()
    return data


def cmd_pitch(args):
    src, out = Path(args.inp), Path(args.out)
    sig = f"{file_sig(src)}|{args.model if args.model == 'rmvpe' else 'torchcrepe-' + args.model}|{HOP_MS}"
    manifest = out.with_suffix(".sig.json")
    if out.exists() and manifest.exists() and read_json(manifest).get("sig") == sig:
        progress("pitch", 100, "Tono ya detectado (caché)")
        return
    pitch(src, out, pick_device(args.device), args.model)
    write_json(manifest, {"sig": sig})


# ── align (wav2vec2 CTC forced alignment) ────────────────────────────────

def strip_accents(s: str) -> str:
    return "".join(c for c in unicodedata.normalize("NFD", s) if unicodedata.category(c) != "Mn")


LYRIC_PARTS = ("lead", "backing", "both", "over", "over3")


def parse_lyrics(text: str):
    """
    Lines → words → chars. Manual hyphens split syllables ('can-tan-do'). Marks tell the generator who
    sings what (they nest, and may stick to the words: "(oh", "oh)", "[siempre]"):
      (texto)     backing vocals / coros                       → their own voice, never the lead
      [texto]     both singers at once, each with their own note
      {texto}     the second voice singing THIS over the main voice (different words, same time)
      {3: texto}  or <texto>: the third voice over the others
      V1: / V2: / V3:  (also A: / B:) at the start of a line: who sings the line in a duet
      V1+V2: (A+B:)    the whole line sung by both
    Returns lines of {"text", "words", "part": [...], "paren": [...], "singer": 1|2|3|None}.
    """
    lines = []
    for raw in text.splitlines():
        line = raw.strip()
        if not line or line.startswith("//"):
            continue
        singer, both_line = None, False
        m = re.match(r"^(?:V?([123])\s*\+\s*V?[123]|([AB])\s*\+\s*[AB])\s*:\s*", line, re.I)
        if m:
            both_line = True
            line = line[m.end():]
        else:
            m = re.match(r"^(?:V?([123])|([AB]))\s*:\s*", line, re.I)
            if m and not line[:m.end()].strip(":").strip().isalpha():   # "A:" / "1:" / "V2:", not a word like "Amor:"
                singer = int(m.group(1)) if m.group(1) else (1 if m.group(2).upper() == "A" else 2)
                line = line[m.end():]
            elif m and m.group(2) and line[:m.end()].strip().upper() in ("A:", "B:"):
                singer = 1 if m.group(2).upper() == "A" else 2
                line = line[m.end():]
        words, parts = [], []
        stack: list[str] = []
        for tok in line.split():
            if tok in ("+", "#", "^"):
                continue
            while tok and tok[0] in "([{<":
                c, tok = tok[0], tok[1:]
                if c == "(":
                    stack.append("backing")
                elif c == "[":
                    stack.append("both")
                elif c == "<":
                    stack.append("over3")
                else:
                    if tok.startswith("3:"):
                        tok, ctx = tok[2:], "over3"
                    elif tok.startswith("2:"):
                        tok, ctx = tok[2:], "over"
                    else:
                        ctx = "over"
                    stack.append(ctx)
            if tok in ("3:", "2:"):        # "{3: texto}" written with a space
                if stack and tok == "3:":
                    stack[-1] = "over3"
                continue
            closes = 0
            while tok and tok[-1] in ")]}>":
                tok, closes = tok[:-1], closes + 1
            if tok:
                words.append(tok)
                parts.append(stack[-1] if stack else ("both" if both_line else "lead"))
            for _ in range(closes):
                if stack:
                    stack.pop()
        if words:
            lines.append({"text": raw.strip(), "words": words, "part": parts,
                          "paren": [pt == "backing" for pt in parts], "singer": singer})
    return lines


def has_backing_words(text: str) -> bool:
    return any(any(line["paren"]) for line in parse_lyrics(text))


def lyric_parts(text: str) -> set:
    """Which marks the lyrics use (subset of LYRIC_PARTS) — decides which stems get aligned."""
    return {pt for line in parse_lyrics(text) for pt in line["part"]}


def singer_hints(text: str, duet: bool = False) -> dict:
    """line index → 1 / 2 from V1: / V2: prefixes. In a duet the marks say it too: a line of (…) words
    is the second singer's, a line with plain words the first singer's ([ ] alone = both: no hint). Without
    any (…) line or prefix the lyrics do not tell the singers apart: no hints, their voices decide."""
    hints = {}
    lines = parse_lyrics(text)
    second = {"backing", "both", "over"}
    marked = any(line.get("singer") or "backing" in line["part"] and set(line["part"]) <= second for line in lines)
    for i, line in enumerate(lines):
        if line.get("singer") in (1, 2):
            hints[i] = line["singer"]
        elif duet and marked:
            parts = set(line["part"])
            if "lead" in parts:
                hints[i] = 1
            elif "backing" in parts and parts <= second:
                hints[i] = 2
    return hints


WORD_STRIP = ".,;:!?¡¿\"()[]{}«»“”‘’…—–"


def clean_word(w: str) -> str:
    return w.strip(WORD_STRIP)


def build_tokens(lines, vocab: dict[str, int], delimiter: str | None, parts=None, only_lines=None):
    """
    Returns (tokens, refs) where tokens is the CTC label sequence and refs maps
    each token index to (line, word, char) or None for delimiters.
    """
    def tok(c: str):
        for cand in (c, c.lower(), c.upper(), strip_accents(c), strip_accents(c).lower(), strip_accents(c).upper()):
            if cand and cand in vocab:
                return vocab[cand]
        return None

    tokens, refs = [], []
    delim_id = vocab.get(delimiter) if delimiter else None
    for li, line in enumerate(lines):
        if only_lines is not None and li not in only_lines:
            continue
        for wi, w in enumerate(line["words"]):
            if parts is not None and line["part"][wi] not in parts:
                continue
            if delim_id is not None and tokens and tokens[-1] != delim_id:
                tokens.append(delim_id)
                refs.append(None)
            for ci, c in enumerate(w):
                if c == "-":
                    continue
                t = tok(c)
                if t is None:
                    continue
                tokens.append(t)
                refs.append((li, wi, ci))
    return tokens, refs


def emissions(model, processor, audio, device, chunk_s=20.0, ctx_s=3.0):
    """Log-probabilities [T, V] for the whole track, computed in overlapping windows."""
    import numpy as np
    import torch
    stride = 320
    total = len(audio)
    chunk = int(chunk_s * SR_MODEL) // stride * stride
    ctx = int(ctx_s * SR_MODEL) // stride * stride
    parts = []
    n_chunks = max(1, math.ceil(total / chunk))
    for k, start in enumerate(range(0, total, chunk)):
        a = max(0, start - ctx)
        b = min(total, start + chunk + ctx)
        seg = audio[a:b]
        if len(seg) < stride * 4:
            seg = np.pad(seg, (0, stride * 4 - len(seg)))
        inputs = processor(seg, sampling_rate=SR_MODEL, return_tensors="pt").input_values.to(device)
        with torch.inference_mode():
            logits = model(inputs).logits[0].float()
        lp = torch.log_softmax(logits, dim=-1).cpu()
        f0 = (start - a) // stride
        f1 = f0 + (min(total, start + chunk) - start) // stride
        parts.append(lp[f0:max(f0 + 1, f1)])
        progress("align", 10 + 60 * (k + 1) / n_chunks, f"Escuchando la letra… {k + 1}/{n_chunks}")
    return torch.cat(parts).numpy()


def ctc_forced_align(logp, tokens, blank: int, pull=None):
    """
    Viterbi over the CTC trellis. Returns the state index per frame (odd = token). pull = (expected frame of each
    token, frames it may be away for free, cost per frame beyond them).
    """
    import numpy as np
    T = logp.shape[0]
    n = len(tokens)
    S = 2 * n + 1
    ext = np.full(S, blank, dtype=np.int64)
    ext[1::2] = tokens
    emit_lp = logp[:, ext]  # (T, S)
    if pull is not None:
        away = np.abs(np.arange(T, dtype=np.float32)[:, None] - np.asarray(pull[0], dtype=np.float32)[None])
        emit_lp[:, 1::2] -= pull[2] * np.maximum(0.0, away - pull[1])
    skip_ok = np.zeros(S, dtype=bool)
    skip_ok[2:] = (ext[2:] != blank) & (ext[2:] != ext[:-2])
    NEG = np.float32(-1e30)
    alpha = np.full(S, NEG, dtype=np.float32)
    alpha[0] = emit_lp[0, 0]
    if S > 1:
        alpha[1] = emit_lp[0, 1]
    bp = np.zeros((T, S), dtype=np.int8)
    a1 = np.empty(S, dtype=np.float32)
    a2 = np.empty(S, dtype=np.float32)
    for t in range(1, T):
        a1[0] = NEG
        a1[1:] = alpha[:-1]
        a2[:2] = NEG
        a2[2:] = alpha[:-2]
        a2[~skip_ok] = NEG
        cand = np.stack((alpha, a1, a2))
        arg = cand.argmax(axis=0)
        alpha = cand[arg, np.arange(S)] + emit_lp[t]
        bp[t] = arg
    s = S - 1 if (S == 1 or alpha[S - 1] >= alpha[S - 2]) else S - 2
    path = np.empty(T, dtype=np.int32)
    s = int(s)
    for t in range(T - 1, -1, -1):
        path[t] = s
        s -= int(bp[t, s])
    return path


def align(src: Path, lyrics_text: str, lang: str, out: Path, device: str, model_name: str | None, parts=None, jobs=None):
    """
    Forced alignment of the lyrics on `src`. `parts` limits the words to those marks (None = all);
    `jobs` = [(line index or None, parts, start_s, end_s or None)] aligns each job on its own slice of
    the audio (a {over} line inside the time span of the line it belongs to) with one model load.
    """
    import numpy as np
    import torch
    from transformers import Wav2Vec2ForCTC, Wav2Vec2Processor

    model_name = model_name or ALIGN_MODELS.get(lang) or ALIGN_MODELS["en"]
    lines = parse_lyrics(lyrics_text)
    if not lines:
        fail("La letra está vacía")
    progress("align", 0, "Cargando modelo de alineación…")
    source = verify.hf_snapshot(model_name) if model_name in verify.HF else model_name    # --model: as given
    processor = Wav2Vec2Processor.from_pretrained(source)
    model = Wav2Vec2ForCTC.from_pretrained(source).to(device).eval()
    vocab = processor.tokenizer.get_vocab()
    blank = vocab.get("<blank>", processor.tokenizer.pad_token_id)   # MMS aligners have an explicit blank
    delimiter = getattr(processor.tokenizer, "word_delimiter_token", None)
    if delimiter is not None and delimiter not in vocab:
        delimiter = None

    progress("align", 5, "Cargando audio…")
    y, _ = load_audio(src, SR_MODEL, mono=True)
    total_s = len(y) / SR_MODEL
    if jobs is None:
        jobs = [(None, parts, 0.0, None)]

    placed = {}    # (li, wi) → chars
    for jn, (li_sel, jparts, a_s, b_s) in enumerate(jobs):
        only = None if li_sel is None else {li_sel}
        tokens, refs = build_tokens(lines, vocab, delimiter, jparts, only)
        if not tokens:
            if li_sel is None:
                fail("Ningún carácter de la letra existe en el vocabulario del modelo")
            continue
        a_i, b_i = int(max(0.0, a_s) * SR_MODEL), int(min(total_s, b_s) * SR_MODEL) if b_s is not None else len(y)
        seg = y[a_i:b_i]
        if len(seg) < SR_MODEL * 0.3:
            continue
        logp = emissions(model, processor, seg, device) if li_sel is None else _emissions_quiet(model, processor, seg, device)
        T = logp.shape[0]
        need = len(tokens) + sum(1 for i in range(1, len(tokens)) if tokens[i] == tokens[i - 1])
        if T < need + 2:
            if li_sel is None:
                fail(f"La letra es demasiado larga para el audio ({len(tokens)} caracteres, {T} cuadros)")
            continue
        if li_sel is None:
            progress("align", 72, "Alineando la letra con el audio…")
        else:
            progress("align", 75 + 20 * (jn + 1) / len(jobs), f"Alineando la voz marcada de la línea {li_sel + 1}…")
        path = ctc_forced_align(logp, tokens, blank)
        starts = np.full(len(tokens), -1, dtype=np.int64)
        ends = np.full(len(tokens), -1, dtype=np.int64)
        score = np.zeros(len(tokens), dtype=np.float64)
        cnt = np.zeros(len(tokens), dtype=np.int64)
        for t in range(T):
            st_ = int(path[t])
            if st_ % 2 == 1:
                k = (st_ - 1) // 2
                if starts[k] < 0:
                    starts[k] = t
                ends[k] = t + 1
                score[k] += float(logp[t, tokens[k]])
                cnt[k] += 1
        score = np.where(cnt > 0, score / np.maximum(cnt, 1), -20.0)
        off = a_i / SR_MODEL
        for k, r in enumerate(refs):
            if r is None or starts[k] < 0:
                continue
            w = lines[r[0]]["words"][r[1]]
            placed.setdefault((r[0], r[1]), []).append({"i": r[2], "c": w[r[2]],
                                                       "start": round(off + starts[k] * ALIGN_FRAME_S, 3),
                                                       "end": round(off + ends[k] * ALIGN_FRAME_S, 3),
                                                       "score": round(float(score[k]), 2)})

    result_lines = []
    for li, line in enumerate(lines):
        words = []
        for wi, w in enumerate(line["words"]):
            chars = placed.get((li, wi), [])
            wd = {"text": w, "chars": chars, "part": line["part"][wi] if line.get("part") else "lead"}
            if line.get("paren") and wi < len(line["paren"]) and line["paren"][wi]:
                wd["paren"] = True
            if chars:
                wd["start"] = chars[0]["start"]
                wd["end"] = chars[-1]["end"]
                wd["score"] = round(float(np.mean([c["score"] for c in chars])), 2)
            words.append(wd)
        result_lines.append({"text": line["text"], "words": words, "singer": line.get("singer")})

    data = {"version": VERSION, "lang": lang, "model": model_name, "frame_s": ALIGN_FRAME_S,
            "duration_s": round(total_s, 2), "lines": result_lines}
    write_json(out, data)
    progress("align", 100, "Letra alineada")
    del model
    if device.startswith("cuda"):
        torch.cuda.empty_cache()
    return data


def _emissions_quiet(model, processor, audio, device):
    """emissions() without its progress lines (many short jobs)."""
    import contextlib, io
    with contextlib.redirect_stdout(io.StringIO()):
        return emissions(model, processor, audio, device)


def over_jobs(main: dict, marks: set) -> list:
    """One alignment job per line that carries {over} / {3: over} words: that line's own time span on
    the backing stem (a little before and after, since the second voice answers or overlaps)."""
    jobs = []
    lines = main.get("lines", [])
    spans = []
    for line in lines:
        ts = [w["start"] for w in line["words"] if w.get("chars")]
        te = [w["end"] for w in line["words"] if w.get("chars")]
        spans.append((min(ts), max(te)) if ts else None)
    for li, line in enumerate(lines):
        parts_here = {w.get("part") for w in line["words"]} & {"over", "over3"}
        if not parts_here:
            continue
        sp = spans[li]
        if sp is None:
            prev = next((spans[k] for k in range(li - 1, -1, -1) if spans[k]), None)
            nxt = next((spans[k] for k in range(li + 1, len(lines)) if spans[k]), None)
            if prev is None and nxt is None:
                continue
            sp = ((prev[1] if prev else max(0.0, nxt[0] - 8.0)), (nxt[0] if nxt else prev[1] + 8.0))
        a, b = max(0.0, sp[0] - 0.4), sp[1] + 1.5
        for part in sorted(parts_here):
            jobs.append((li, {part}, a, b))
    return jobs


def cmd_align(args):
    src, out = Path(args.inp), Path(args.out)
    lyrics_text = Path(args.lyrics).read_text(encoding="utf-8-sig")
    model_name = args.model or ALIGN_MODELS.get(args.lang) or ALIGN_MODELS["en"]
    parts = getattr(args, "parts", None)
    jobs = getattr(args, "jobs", None)
    sig = text_sig(file_sig(src), lyrics_text, args.lang, model_name, str(VERSION), ",".join(sorted(parts)) if parts else "",
                   json.dumps([(j[0], sorted(j[1]), round(j[2], 2), round(j[3], 2) if j[3] else None) for j in jobs]) if jobs else "")
    manifest = out.with_suffix(".sig.json")
    if out.exists() and manifest.exists() and read_json(manifest).get("sig") == sig:
        progress("align", 100, "Letra ya alineada (caché)")
        return
    align(src, lyrics_text, args.lang, out, pick_device(args.device), args.model, parts, jobs)
    write_json(manifest, {"sig": sig})


def merge_aligned(main: dict, *extras: dict) -> dict:
    """Words the main alignment did not place (marks sung on another stem) come from the extra passes."""
    for extra in extras:
        for li, line in enumerate(extra.get("lines", [])):
            if li >= len(main["lines"]):
                break
            for wi, w in enumerate(line["words"]):
                if wi < len(main["lines"][li]["words"]) and not main["lines"][li]["words"][wi].get("chars") and w.get("chars"):
                    main["lines"][li]["words"][wi] = w
    return main


def _syllable_count(word: str) -> int:
    import re as _re
    return max(1, len(_re.findall(r"[aeiouáéíóúüy]+", strip_accents(word).lower())))


def squeezed_segments(main: dict, min_s_per_syl: float = 0.09) -> list:
    """
    Runs of words (one line, one mark) that the sequential alignment crammed into less time than
    they can be sung: a second singer sang them at the same time as the words before them.
    → [(line index, part, [word indices], window start s, window end s)]
    """
    lines = main.get("lines", [])
    spans = []
    for line in lines:
        ts = [w["start"] for w in line["words"] if w.get("chars")]
        te = [w["end"] for w in line["words"] if w.get("chars")]
        spans.append((min(ts), max(te)) if ts else None)
    # what a sung syllable lasts in this song: the sequential pass crams a segment when it gives its
    # syllables well under that
    durs = []
    for line in lines:
        for w in line["words"]:
            if w.get("chars"):
                durs.append((w["end"] - w["start"]) / _syllable_count(w["text"]))
    if durs:
        durs.sort()
        min_s_per_syl = max(min_s_per_syl, 0.6 * durs[len(durs) // 2])
    out = []
    for li, line in enumerate(lines):
        words = line["words"]
        i = 0
        while i < len(words):
            part = words[i].get("part") or "lead"
            j = i
            while j < len(words) and (words[j].get("part") or "lead") == part:
                j += 1
            run = [k for k in range(i, j) if words[k].get("chars")]
            if len(run) >= 1 and part in ("lead", "backing", "both"):
                span = words[run[-1]]["end"] - words[run[0]]["start"]
                syls = sum(_syllable_count(words[k]["text"]) for k in run)
                # crammed, or a change of singer inside the line (the second one often sings over
                # the first: worth trying on each stem — the better score decides)
                mixed = len({(w.get("part") or "lead") for w in words if w.get("chars")} - {"both"}) >= 2
                if syls >= 2 and (span < min_s_per_syl * syls or (mixed and i > 0)):
                    prev = next((spans[k] for k in range(li - 1, -1, -1) if spans[k]), None)
                    nxt = next((spans[k] for k in range(li + 1, len(lines)) if spans[k]), None)
                    a = max(0.0, (prev[0] if prev and len(run) == len([w for w in words if w.get("chars")]) else words[run[0]]["start"]) - 2.5)
                    b = (nxt[0] + 1.0) if nxt else words[run[-1]]["end"] + 3.0
                    if spans[li]:
                        a = min(a, spans[li][0] - 0.5)
                    out.append((li, part, run, a, b))
            i = j
    return out


def replace_words(main: dict, candidates: list, segments: list, min_s_per_syl: float = 0.09, margin: float = 1.0) -> int:
    """
    For each segment, the placement (from `candidates` = [(stem name, aligned data)]) with the best
    score that is not crammed replaces the main words when it beats the sequential placement by
    `margin` (a crammed one is replaced by the best fitting candidate); the words remember their stem.
    """
    replaced = 0
    for li, part, run, a, b in segments:
        ws0 = main["lines"][li]["words"]
        span0 = ws0[run[-1]]["end"] - ws0[run[0]]["start"]
        syls0 = sum(_syllable_count(ws0[k]["text"]) for k in run)
        crammed = span0 < min_s_per_syl * syls0
        score0 = sum(ws0[k].get("score", -20.0) for k in run) / len(run)
        best, best_score, best_stem = None, None, None
        for stem, data in candidates:
            if li >= len(data.get("lines", [])):
                continue
            ws = data["lines"][li]["words"]
            if any(k >= len(ws) or not ws[k].get("chars") for k in run):
                continue
            span = ws[run[-1]]["end"] - ws[run[0]]["start"]
            syls = sum(_syllable_count(ws[k]["text"]) for k in run)
            if span < min_s_per_syl * syls:
                continue
            if stem == "lead":
                # the lead stem carries one singer at a time: a placement over the other singer's
                # words of the line (which sit on that stem) is the aligner stretching, not a duet
                cs, ce = ws[run[0]]["start"], ws[run[-1]]["end"]
                other = [w for k, w in enumerate(ws0) if k not in run and w.get("chars") and (w.get("part") or "lead") != part]
                ov = sum(max(0.0, min(ce, w["end"]) - max(cs, w["start"])) for w in other)
                if ov > 0.15 * max(0.01, ce - cs):
                    continue
            score = sum(ws[k].get("score", -20.0) for k in run) / len(run)
            if best_score is None or score > best_score:
                best, best_score, best_stem = ws, score, stem
        if best is None or (not crammed and best_score < score0 + margin):
            continue
        for k in run:
            w = dict(best[k])
            w["stem"] = best_stem
            main["lines"][li]["words"][k] = w
        replaced += 1
    return replaced


# ── notes (syllables → notes + phrases) ──────────────────────────────────

MIN_NOTE_S = 0.06
VOICED_CONF = 0.35
GATE_DB = -45.0
GAP_TOLERANCE_S = 0.08
ONSET_SEARCH_S = 0.25
MIDI_LO, MIDI_HI = 36, 84
# tunable behaviour (see bench.py)
OPT = {
    "snap": True,          # move CTC onsets to the nearest acoustic boundary
    "snap_before": 0.14,   # window before the CTC onset (s)
    "snap_after": 0.04,    # window after (s)
    "rise_db": 8.0,        # energy rise that counts as a boundary
    "jump_st": 1.0,        # pitch jump (semitones) that counts as a boundary
    "pitch_trim": False,   # ignore the scoop at the start and the release at the end
    "cut_at_step": True,   # end the note where the pitch steps to another level
    "step_st": 1.0,        # semitones that count as a pitch step
    "step_len": 0.14,      # a level must hold this long (s) to count
    "slides": True,        # melismas: "+" notes for the stable levels after the first
    "slide_min": 0.16,     # a later level must hold this long (s) to become a "+" note
    "slide_last": 0.12,    # the syllable's last level may be a little shorter
    "slide_st": 1.5,       # and differ this much (semitones) from the level before it
    "slide_gap": 0.10,     # a "+" note must also be at least this far (s) from the syllable's onset
}


def pitch_segments(midi, voiced, a, b, hop_s):
    """Splits frames [a, b] into stretches of stable pitch: [(start_frame, end_frame_excl, median_midi)]."""
    import numpy as np
    k = max(2, int(round(OPT["step_len"] / hop_s)))
    segs = []
    cur_start, cur = a, []
    f = a
    while f <= b:
        if not voiced[f] or np.isnan(midi[f]):
            f += 1
            continue
        cur.append(midi[f])
        if len(cur) >= k:
            ahead = [midi[g] for g in range(f + 1, min(b + 1, f + 1 + k)) if voiced[g] and not np.isnan(midi[g])]
            if len(ahead) >= k - 1:
                ref = float(np.median(cur[-k * 2:]))
                nxt = float(np.median(ahead))
                if abs(nxt - ref) >= OPT["step_st"] and float(np.std(ahead)) < 0.8:
                    segs.append((cur_start, f + 1, float(np.median(cur))))
                    cur_start, cur = f + 1, []
        f += 1
    segs.append((cur_start, b + 1, float(np.median(cur)) if cur else None))
    return segs


def boundary_frames(voiced, db, midi, hop_s):
    """Frames that look like syllable onsets: voicing onsets, energy rises, pitch jumps."""
    import numpy as np
    n = len(voiced)
    k = max(1, int(round(0.03 / hop_s)))
    cand = np.zeros(n, dtype=bool)
    # voicing onset
    cand[1:] |= voiced[1:] & ~voiced[:-1]
    # energy rise over 60 ms
    rise = np.zeros(n)
    rise[k:n - k] = db[2 * k:] - db[:n - 2 * k]
    cand |= rise >= OPT["rise_db"]
    # pitch jump between the 50 ms before and after
    m = np.where(np.isnan(midi), 0.0, midi)
    w = max(2, int(round(0.05 / hop_s)))
    for f in range(w, n - w):
        if not (voiced[f - w:f].all() and voiced[f:f + w].all()):
            continue
        if abs(np.median(m[f:f + w]) - np.median(m[f - w:f])) >= OPT["jump_st"]:
            cand[f] = True
    # keep the first frame of each run of candidates
    first = cand.copy()
    first[1:] &= ~cand[:-1]
    return np.flatnonzero(first)


VOWELS = set("aeiouáéíóúüàèìòùâêîôûäëïöñ")


def has_vowel(s: str, allow_y: bool = True) -> bool:
    t = s.lower()
    return any(c in VOWELS for c in t) or (allow_y and "y" in t)


def syllabify(word_clean: str, lang: str, dic):
    """Split points (indices into word_clean) — manual hyphens win, else pyphen.
    Every piece must contain a vowel (hyphenation patterns cut off 'y-our', 't-hou-sand')."""
    if "-" in word_clean.strip("-"):
        parts = [p for p in word_clean.split("-")]
        idx, cuts = 0, []
        for p in parts[:-1]:
            idx += len(p) + 1
            cuts.append(idx)
        return cuts
    if dic is None or len(word_clean) < 2:
        return []
    core = strip_accents(word_clean).lower() if lang == "en" else word_clean.lower()
    try:
        cuts = sorted(int(c) for c in dic.positions(core))
    except Exception:
        return []
    bounds = [0] + [c for c in cuts if 0 < c < len(core)] + [len(core)]
    pieces = [(bounds[i], bounds[i + 1]) for i in range(len(bounds) - 1)]
    # merge vowel-less pieces into the previous one (or the next for the first)
    merged = []
    for a, b in pieces:
        text = core[a:b]
        only_y = has_vowel(text, allow_y=True) and not has_vowel(text, allow_y=False)
        if merged and (not has_vowel(text) or (only_y and len(text) == 1)):
            merged[-1] = (merged[-1][0], b)
        else:
            merged.append((a, b))
    if len(merged) > 1 and not has_vowel(core[merged[0][0]:merged[0][1]], allow_y=False):
        merged[1] = (merged[0][0], merged[1][1])
        merged.pop(0)
    return [a for a, _ in merged[1:]]


NOTE_PARTS = {"lead": {"lead", "both"}, "backing": {"backing"}, "both": {"both"}, "over": {"over"}, "over3": {"over3"},
              "duet": {"lead", "both", "backing"}, "all": set(LYRIC_PARTS)}


def build_notes(f0: dict, aligned: dict, lang: str, which: str = "lead"):
    """
    which: "lead" = the main voice (plain words and [both] words), "backing" = (…) words, "both" =
    [ ] words only, "over" = { } words, "over3" = {3: } words, "all" = every word.
    """
    wanted = NOTE_PARTS[which]
    import numpy as np
    try:
        import pyphen
        dic = pyphen.Pyphen(lang=PYPHEN_LANG.get(lang, "en_US"), left=1, right=1)
    except Exception:
        dic = None

    hop_s = f0["hop_ms"] / 1000.0
    hz = np.asarray(f0["hz"], dtype=np.float64)
    conf = np.asarray(f0["conf"], dtype=np.float64)
    db = np.asarray(f0["db"], dtype=np.float64)
    n = len(hz)
    voiced = (conf >= VOICED_CONF) & (hz > 0) & (db >= GATE_DB)
    midi = np.where(hz > 0, 69 + 12 * np.log2(np.maximum(hz, 1e-6) / 440.0), np.nan)

    def fr(t: float) -> int:
        return int(min(max(0, round(t / hop_s)), n - 1))

    snap = OPT["snap"] and not aligned.get("keep_times")
    bnd = boundary_frames(voiced, db, midi, hop_s) if snap else np.zeros(0, dtype=np.int64)

    # 1. syllables with CTC times
    syls = []  # dicts: line, word, text, last, start, end, score
    for li, line in enumerate(aligned["lines"]):
        for wi, w in enumerate(line["words"]):
            raw = w["text"]
            chars = w.get("chars") or []
            if not chars:
                continue
            if (w.get("part") or ("backing" if w.get("paren") else "lead")) not in wanted:
                continue
            if w.get("syl"):
                # already one syllable with its own time (e.g. the lyric events of a .chart)
                text = raw.strip()
                last = not text.endswith("-")
                syls.append({
                    "line": li, "word": wi, "text": text.rstrip("-"), "last": last, "part": w.get("part", "lead"),
                    "start": chars[0]["start"], "cend": chars[-1]["end"],
                    "score": float(np.mean([c.get("score", 0.0) for c in chars])),
                })
                continue
            lead = len(raw) - len(raw.lstrip(WORD_STRIP))
            core = clean_word(raw)
            if not core:
                continue
            cuts = syllabify(core, lang, dic)
            bounds = [0] + cuts + [len(core)]
            pieces = []
            for a, b in zip(bounds[:-1], bounds[1:]):
                text = core[a:b].strip("-")
                if not text:
                    continue
                lo, hi = lead + a, lead + b
                cs = [c for c in chars if lo <= c["i"] < hi]
                pieces.append({"text": text, "chars": cs})
            # a piece without timed chars (e.g. "'") merges into its neighbour
            merged, carry = [], ""
            for p in pieces:
                if not p["chars"]:
                    if merged:
                        merged[-1]["text"] += p["text"]
                    else:
                        carry += p["text"]
                    continue
                p["text"] = carry + p["text"]
                carry = ""
                merged.append(p)
            if carry and merged:
                merged[-1]["text"] += carry
            for k, p in enumerate(merged):
                syls.append({
                    "line": li, "word": wi, "text": p["text"], "last": k == len(merged) - 1, "part": w.get("part", "lead"),
                    "start": p["chars"][0]["start"], "cend": p["chars"][-1]["end"],
                    "score": float(np.mean([c["score"] for c in p["chars"]])),
                })

    syls.sort(key=lambda s: (s["start"], s["line"], s["word"]))

    # 2. timing: onset to voiced frame, end by voiced run bounded by the next onset
    notes = []
    for i, s in enumerate(syls):
        st = s["start"]
        prev_end = notes[-1]["start"] + 0.02 if notes else 0.0
        nxt = syls[i + 1]["start"] if i + 1 < len(syls) else st + 3.0
        review = []
        if len(bnd):
            lo, hi = fr(max(prev_end, st - OPT["snap_before"])), fr(min(nxt - 0.02, st + OPT["snap_after"]))
            near = bnd[(bnd >= lo) & (bnd <= hi)]
            if len(near):
                best = near[np.argmin(np.abs(near * hop_s - st))]
                st = best * hop_s
        f_st = fr(st)
        if not voiced[f_st]:
            lim = fr(min(st + ONSET_SEARCH_S, nxt))
            hit = None
            for f in range(f_st, lim + 1):
                if voiced[f]:
                    hit = f
                    break
            if hit is not None:
                st = hit * hop_s
                f_st = hit
            else:
                review.append("sin voz")
        # end: last voiced frame of the run from f_st (gaps up to GAP_TOLERANCE), < nxt
        f_lim = fr(nxt) - 1
        end_f = f_st
        gap = 0
        gap_max = int(round(GAP_TOLERANCE_S / hop_s))
        for f in range(f_st, max(f_st, f_lim) + 1):
            if voiced[f]:
                end_f = f
                gap = 0
            else:
                gap += 1
                if gap > gap_max:
                    break
        end = (end_f + 1) * hop_s
        end = max(end, min(s["cend"], nxt))
        end = min(end, nxt)
        if end - st < MIN_NOTE_S:
            end = min(max(st + MIN_NOTE_S, end), max(nxt, st + 0.02))
        if end <= st:
            end = st + 0.02
        # pitch: median of voiced frames in [st, end], skipping the scoop and the release
        a, b = fr(st), fr(end)
        if OPT["pitch_trim"] and end - st >= 0.15:
            a, b = fr(st + 0.04), fr(end - 0.03)
        sel = voiced[a:b + 1] & ~np.isnan(midi[a:b + 1])
        if not sel.any():
            a, b = fr(st), fr(end)
            sel = voiced[a:b + 1] & ~np.isnan(midi[a:b + 1])
        extra = []
        if sel.any():
            # the note's pitch is its first stable level (≥ step_len), else the longest one
            m = float(np.median(midi[a:b + 1][sel]))
            segs = [sg for sg in pitch_segments(midi, voiced, a, b, hop_s) if sg[2] is not None]
            if len(segs) > 1:
                k0 = next((k for k, sg in enumerate(segs) if (sg[1] - sg[0]) * hop_s >= OPT["step_len"]), None)
                if k0 is None:
                    k0 = max(range(len(segs)), key=lambda k: segs[k][1] - segs[k][0])
                m = segs[k0][2]
                if OPT["slides"] and k0 + 1 < len(segs):
                    # melisma: a later level that holds long enough and clearly moves away from the level
                    # before it becomes a "+" note (a slide in the game). Short wobbles do not: they are
                    # absorbed, and a syllable without real slides keeps its whole length.
                    ref_m = m
                    for j, (sa, sb, sm) in enumerate(segs[k0 + 1:], start=k0 + 1):
                        is_last = j == len(segs) - 1
                        seg_len = (sb - sa) * hop_s
                        if extra and abs(sm - extra[-1]["midi"]) < OPT["slide_st"]:
                            extra[-1]["end"] = round(min(sb * hop_s, end), 3)
                            continue
                        long_enough = seg_len >= (OPT["slide_last"] if is_last else OPT["slide_min"])
                        far_enough = abs(sm - ref_m) >= OPT["slide_st"] and sa * hop_s - st >= OPT["slide_gap"]
                        if long_enough and far_enough:
                            extra.append({"start": round(sa * hop_s, 3), "end": round(min(sb * hop_s, end), 3), "midi": sm})
                            ref_m = sm
                        elif extra:
                            extra[-1]["end"] = round(min(sb * hop_s, end), 3)
                elif OPT["cut_at_step"] and not OPT["slides"] and k0 + 1 < len(segs):
                    end = max(segs[k0][1] * hop_s, st + MIN_NOTE_S)
            p = int(round(m))
            vconf = float(np.mean(conf[a:b + 1][sel]))
        else:
            p = notes[-1]["midi"] if notes else 60
            vconf = 0.0
            if "sin voz" not in review:
                review.append("sin voz")
        while p < MIDI_LO:
            p += 12
        while p > MIDI_HI:
            p -= 12
        if s["score"] < -6.0:
            review.append("letra dudosa")
        first_end = extra[0]["start"] if extra else end
        notes.append({
            "start": round(st, 3), "end": round(first_end, 3), "midi": p,
            "text": s["text"] + ("" if s["last"] else "-"),
            "line": s["line"], "word": s["word"], "part": s.get("part", "lead"),
            "conf": round(vconf, 2), "score": round(s["score"], 2),
            "review": ", ".join(review) if review else "",
        })
        for e in extra:
            pe = int(round(e["midi"]))
            while pe < MIDI_LO:
                pe += 12
            while pe > MIDI_HI:
                pe -= 12
            notes.append({
                "start": e["start"], "end": e["end"], "midi": pe, "text": "+",
                "line": s["line"], "word": s["word"], "part": s.get("part", "lead"),
                "conf": round(vconf, 2), "score": round(s["score"], 2), "review": "",
            })

    # never two notes at the same instant, never overlapping (two .chart lyrics on one tick, etc.)
    for k in range(1, len(notes)):
        if notes[k]["start"] <= notes[k - 1]["start"]:
            notes[k]["start"] = round(notes[k - 1]["start"] + 0.02, 3)
        if notes[k - 1]["end"] > notes[k]["start"]:
            notes[k - 1]["end"] = notes[k]["start"]
        if notes[k]["end"] < notes[k]["start"] + 0.02:
            notes[k]["end"] = round(notes[k]["start"] + 0.02, 3)

    # 3. phrases: one per line, padded, never overlapping
    phrases = []
    for li, line in enumerate(aligned["lines"]):
        mine = [x for x in notes if x["line"] == li]
        if not mine:
            continue
        ps = max(0.0, min(x["start"] for x in mine) - 0.05)
        pe = max(x["end"] for x in mine) + 0.05
        if phrases and ps < phrases[-1]["end"]:
            ps = phrases[-1]["end"]
            phrases[-1]["end"] = min(phrases[-1]["end"], min(x["start"] for x in mine))
        phrases.append({"start": round(ps, 3), "end": round(pe, 3), "line": li, "text": line["text"]})

    return notes, phrases


HARM = {
    "db": -28.0,        # backing energy (dB re. the louder of lead / backing) that counts as singing
    "conf": 0.5,        # torchcrepe periodicity
    "cover": 0.5,       # fraction of a lead note that must have backing activity
    "min_extra": 0.15,  # backing-only stretches shorter than this are ignored (s)
    "gap": 0.08,        # bridged gaps inside a backing-only stretch (s)
}


def build_harmony(f0_lead: dict, f0_back: dict, notes: list):
    """
    Notes for a harmony voice from the backing-vocal pitch track: a note per lead
    syllable where the backing sings too (same time and text, its own pitch), plus
    textless notes where only the backing sings.
    """
    import numpy as np
    hop_s = f0_back["hop_ms"] / 1000.0
    hz = np.asarray(f0_back["hz"], dtype=np.float64)
    conf = np.asarray(f0_back["conf"], dtype=np.float64)
    db = np.asarray(f0_back["db"], dtype=np.float64)
    db_lead = np.asarray(f0_lead["db"], dtype=np.float64)
    n = len(hz)
    # both dB tracks are relative to their own peak: put them on the louder one
    lead_peak_ratio = 0.0
    if "peak_db" in f0_back and "peak_db" in f0_lead:
        lead_peak_ratio = f0_back["peak_db"] - f0_lead["peak_db"]   # >0: backing peak louder
    db_rel = db + min(0.0, lead_peak_ratio)
    active = (db_rel >= HARM["db"]) & (conf >= HARM["conf"]) & (hz > 0)
    midi = np.where(hz > 0, 69 + 12 * np.log2(np.maximum(hz, 1e-6) / 440.0), np.nan)

    def fr(t):
        return int(min(max(0, round(t / hop_s)), n - 1))

    def level(a, b):
        sel = active[a:b + 1] & ~np.isnan(midi[a:b + 1])
        if not sel.any():
            return None, 0.0
        segs = [sg for sg in pitch_segments(midi, active, a, b, hop_s) if sg[2] is not None]
        m = float(np.median(midi[a:b + 1][sel]))
        if len(segs) > 1:
            k0 = next((k for k, sg in enumerate(segs) if (sg[1] - sg[0]) * hop_s >= OPT["step_len"]), None)
            if k0 is None:
                k0 = max(range(len(segs)), key=lambda k: segs[k][1] - segs[k][0])
            m = segs[k0][2]
        p = int(round(m))
        while p < MIDI_LO:
            p += 12
        while p > MIDI_HI:
            p -= 12
        return p, float(np.mean(conf[a:b + 1][sel]))

    out = []
    covered = np.zeros(n, dtype=bool)
    for x in notes:
        if x["text"] == "+":
            continue
        a, b = fr(x["start"]), fr(x["end"])
        covered[a:b + 1] = True
        frac = float(active[a:b + 1].mean()) if b >= a else 0.0
        if frac < HARM["cover"]:
            continue
        p, c = level(a, b)
        if p is None:
            continue
        out.append({"start": x["start"], "end": x["end"], "midi": p, "text": x["text"], "line": x["line"],
                    "word": x["word"], "conf": round(c, 2), "score": 0.0,
                    "review": "" if abs(p - x["midi"]) >= 1 else "unísono"})

    # backing-only stretches → textless notes, one per stable pitch level
    extra = active & ~covered
    gap_max = int(round(HARM["gap"] / hop_s))
    i = 0
    while i < n:
        if not extra[i]:
            i += 1
            continue
        j = i
        gap = 0
        last = i
        while j < n and gap <= gap_max:
            if extra[j]:
                last = j
                gap = 0
            else:
                gap += 1
            j += 1
        if (last - i + 1) * hop_s >= HARM["min_extra"]:
            segs = [sg for sg in pitch_segments(midi, active, i, last, hop_s) if sg[2] is not None]
            for sa, sb, sm in segs:
                if (sb - sa) * hop_s < 0.1:
                    continue
                p = int(round(sm))
                while p < MIDI_LO:
                    p += 12
                while p > MIDI_HI:
                    p -= 12
                out.append({"start": round(sa * hop_s, 3), "end": round(sb * hop_s, 3), "midi": p, "text": "",
                            "line": -1, "word": -1, "conf": round(float(np.mean(conf[sa:sb])), 2), "score": 0.0,
                            "review": "sin letra"})
        i = last + 1
    out.sort(key=lambda x: x["start"])
    # never two notes at the same instant, never overlapping
    for k in range(1, len(out)):
        if out[k]["start"] <= out[k - 1]["start"]:
            out[k]["start"] = round(out[k - 1]["start"] + 0.02, 3)
        if out[k]["start"] < out[k - 1]["end"]:
            out[k - 1]["end"] = out[k]["start"]
        if out[k]["end"] < out[k]["start"] + 0.02:
            out[k]["end"] = round(out[k]["start"] + 0.02, 3)
    coverage = float(active.mean())
    return out, coverage


def _merge_written(h: dict, written: list, written_phrases: list):
    """Written notes (marks in the lyrics) win over the automatic harmony where they overlap; on the
    lines that carry marks the automatic 'same syllable as the lead' copies are separation leakage."""
    marked_lines = {p["line"] for p in written}
    keep = [x for x in h["notes"] if x["line"] not in marked_lines
            and not any(x["start"] < p["end"] and x["end"] > p["start"] for p in written)]
    merged = sorted(keep + written, key=lambda x: x["start"])
    for k in range(1, len(merged)):
        if merged[k]["start"] <= merged[k - 1]["start"]:
            merged[k]["start"] = round(merged[k - 1]["start"] + 0.02, 3)
        if merged[k - 1]["end"] > merged[k]["start"]:
            merged[k - 1]["end"] = merged[k]["start"]
    h["notes"] = merged
    h["detected"] = True
    h["phrases"] = sorted(h["phrases"] + written_phrases, key=lambda x: x["start"])
    with_text = sum(1 for x in merged if x["text"])
    h["stats"] = {"notes": len(merged), "with_text": with_text, "extra": len(merged) - with_text}


def cmd_notes(args, f0=None, aligned=None, source=None, f0_backs=None, arrangement: str = "auto", poly=None, voices: int = 1,
              f0_lead=None, by_voice=False, pair=False):
    """f0: the track the words were aligned on; f0_lead: the lead singer's stem when that is another one
    (what the backing voices are compared with); by_voice: a duet whose ( ) words do not say who sings."""
    f0 = f0 or read_json(Path(args.f0))
    f0_lead = f0_lead or f0
    aligned = aligned or read_json(Path(args.align))
    lang = aligned.get("lang", "en")
    duet_alt = arrangement == "duet-alt"
    line_singer = {}
    if duet_alt:
        for li, line in enumerate(aligned["lines"]):
            if line.get("singer") in (1, 2):
                line_singer[li] = line["singer"]
    # who the lyrics say sings a word: its line's prefix, else ( ) = the second singer and plain = the first. When they
    # do not tell the singers apart, 0 = the line's singer, as detect_singers hears it (−1 = the other one)
    line_parts = [{w.get("part") or ("backing" if w.get("paren") else "lead") for w in line["words"]} for line in aligned["lines"]]
    told = not by_voice and (bool(line_singer) or any("backing" in p and p <= {"backing", "both", "over"} for p in line_parts))

    def singer_of(x):
        if x["line"] in line_singer:
            return line_singer[x["line"]]
        if x.get("part") == "backing":
            return 2 if not by_voice else -1 if "lead" in line_parts[x["line"]] else 0
        return 1 if told and x.get("part") != "both" else 0
    if duet_alt:
        # each singer's words are their own stream (they overlap when both sing at once)
        notes, phrases = build_notes(f0, aligned, lang, which="lead")
        notes2, phrases2 = build_notes(f0, aligned, lang, which="backing")
        notes = sorted(notes + notes2, key=lambda x: (x["start"], x["line"], x["word"]))
        by_line = {}
        for ph in phrases + phrases2:
            cur = by_line.get(ph["line"])
            if cur is None:
                by_line[ph["line"]] = dict(ph)
            else:
                cur["start"] = min(cur["start"], ph["start"]); cur["end"] = max(cur["end"], ph["end"])
        phrases = sorted(by_line.values(), key=lambda ph: ph["start"])
    else:
        notes, phrases = build_notes(f0, aligned, lang, which="lead")
    for x in notes:
        if x.get("part") == "both":
            x["both"] = True
        if duet_alt:
            x["singer"] = singer_of(x)
    parts_used = {w.get("part") or ("backing" if w.get("paren") else "lead") for line in aligned["lines"] for w in line["words"] if w.get("chars")}
    if duet_alt and f0_backs:
        # words re-aligned on the backing stem sing there: their pitch too; the other ( ) words take the
        # backing's pitch only where the backing is the louder stem during the note
        on_backing = {(li, wi) for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"]) if w.get("stem") == "backing"}
        dual = {(li, wi) for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"]) if w.get("stem")}
        # one singer's note runs on into the other's turn only when they really sing at once (the
        # other's words were placed on the backing stem); otherwise it ends where the other starts
        # (the lead stem carries whoever sings, so a held note would swallow the next singer's words)
        drop = set()
        for i, x in enumerate(notes):
            if (x["line"], x["word"]) in dual or x.get("singer") not in (1, 2) or id(x) in drop:
                continue
            for y in notes[i + 1:]:
                if y["start"] >= x["end"]:
                    break
                if y.get("singer") in (1, 2) and y["singer"] != x["singer"] and y["start"] > x["start"] + 0.05                         and (y["line"], y["word"]) not in dual:
                    x["end"] = round(y["start"], 3)
                    # the word's later melisma pieces ("+") after that point go too
                    for z in notes[i + 1:]:
                        if z is not y and z.get("singer") == x["singer"] and (z["line"], z["word"]) == (x["line"], x["word"]) and z["start"] >= y["start"] - 0.001:
                            drop.add(id(z))
                    break
        notes = [x for x in notes if id(x) not in drop]
        pitch_from_f0([x for x in notes if (x["line"], x["word"]) in on_backing], f0_backs[0])
        repitch_by_stem([x for x in notes if x.get("part") == "backing" and (x["line"], x["word"]) not in on_backing], f0, f0_backs[0])
        # { } words: the other singer over this line, aligned and pitched on the backing stem
        if "over" in parts_used:
            over_notes, _ = build_notes(f0_backs[0], aligned, lang, which="over")
            if poly is not None:
                repitch_with_poly(over_notes, poly, notes, upper=True)
            for x in over_notes:
                x["singer"] = -1            # "the other one" of the line's singer
                x["part"] = "over"
            notes = sorted(notes + over_notes, key=lambda x: x["start"])
    data = {
        "version": VERSION, "lang": lang, "source": source or "", "arrangement": arrangement,
        "models": {"pitch": f0.get("model"), "align": aligned.get("model")},
        "stats": {"notes": len(notes), "phrases": len(phrases),
                  "review": sum(1 for x in notes if x["review"])},
        "notes": notes, "phrases": phrases,
    }
    harmonies = []
    if f0_backs and poly is not None:
        # polyphonic: the lead's syllables with the backing's pitch (upper voice → V2, lower → V3),
        # the backing's own notes (without words) where it sings something else
        import numpy as np
        duet = arrangement in ("duet-alt", "duet-harm")
        hp = {"cover": 0.25} if arrangement == "duet-harm" else None
        hv, coverage = build_harmony_poly(f0_lead, f0_backs[0], notes, poly, voices_out=max(1, voices - 1), p=hp, duet=duet)
        for k, hnotes in enumerate(hv):
            with_text = sum(1 for x in hnotes if x["text"])
            detected = len(hnotes) >= 8 and (coverage >= 0.02 or k > 0)
            pitched = [x["midi"] for x in hnotes if x["text"]] or [x["midi"] for x in hnotes] or [60]
            for x in hnotes:
                x["part"] = "auto"
            harmonies.append({
                "detected": detected, "coverage": round(coverage, 3), "model": "basic-pitch",
                "median_midi": float(np.median(pitched)),
                "notes": hnotes if detected else [], "phrases": phrases if detected else [],
                "stats": {"notes": len(hnotes), "with_text": with_text, "extra": len(hnotes) - with_text},
            })
        data["models"]["karaoke"] = KARAOKE_MODEL
        data["models"]["poly"] = "basic-pitch"
        if duet_alt and harmonies:
            # where both singers' words are already written (two streams at once) the analysis only repeats them
            main_iv = [(x["start"], x["end"], x.get("singer")) for x in notes if x["text"] != "+" and x.get("singer") in (1, 2, -1)]
            keep = []
            for h in harmonies[0]["notes"]:
                present = {sg for a, b, sg in main_iv if a < h["end"] and b > h["start"]}
                if len(present) >= 2:
                    continue
                keep.append(h)
            harmonies[0]["notes"] = keep
            harmonies[0]["stats"] = {"notes": len(keep), "with_text": sum(1 for x in keep if x["text"]), "extra": sum(1 for x in keep if not x["text"])}
    elif f0_backs:
        import numpy as np
        for f0_back in f0_backs:
            hnotes, coverage = build_harmony(f0_lead, f0_back, notes)
            for x in hnotes:
                x["part"] = "auto"
            with_text = sum(1 for x in hnotes if x["text"])
            detected = len(hnotes) >= 8 and coverage >= 0.02
            pitched = [x["midi"] for x in hnotes if x["text"]] or [x["midi"] for x in hnotes] or [60]
            harmonies.append({
                "detected": detected, "coverage": round(coverage, 3), "model": KARAOKE_MODEL,
                "median_midi": float(np.median(pitched)),
                "notes": hnotes if detected else [], "phrases": phrases if detected else [],
                "stats": {"notes": len(hnotes), "with_text": with_text, "extra": len(hnotes) - with_text},
            })
        # the higher line first (→ V2), the lower one second (→ V3)
        harmonies.sort(key=lambda h: (-int(h["detected"]), -h["median_midi"]))
        data["models"]["karaoke"] = KARAOKE_MODEL

    def blank():
        return {"detected": True, "coverage": 0.0, "model": "lyrics", "median_midi": 60.0,
                "notes": [], "phrases": [], "stats": {"notes": 0, "with_text": 0, "extra": 0}}

    # written second voice: (…) coros, [both] with its own pitch, {over} — all pitched on the backing stem
    second_parts = [p for p in (() if pair else ("both",) if duet_alt else ("backing", "both", "over")) if p in parts_used]
    if second_parts:
        f0_2 = f0_backs[0] if f0_backs else f0
        written, wphr = [], []
        for part in second_parts:
            n2, p2 = build_notes(f0_2, aligned, lang, which=part)
            for x in n2 + p2:
                x["paren"] = part == "backing"
            written += n2
            wphr += p2
        if poly is not None:
            repitch_with_poly(written, poly, notes, upper=True)
        if not harmonies:
            harmonies.append(blank())
        _merge_written(harmonies[0], written, wphr)
        harmonies[0]["paren_notes"] = sum(1 for x in written if x.get("paren"))
        data["stats"]["paren_notes"] = harmonies[0]["paren_notes"]
        data["stats"]["written_notes"] = len(written)
    # written third voice: {3: …} / <…>, and [both] words on the third stem when there is one
    third_parts = [p for p in ("over3",) if p in parts_used] + (["both"] if "both" in parts_used and not pair and (len(f0_backs or []) >= 2 or (poly is not None and voices >= 3)) else [])
    if third_parts:
        f0_3 = f0_backs[1] if f0_backs and len(f0_backs) >= 2 else (f0_backs[0] if f0_backs else f0)
        written, wphr = [], []
        for part in third_parts:
            n3, p3 = build_notes(f0_3, aligned, lang, which=part)
            written += n3
            wphr += p3
        if poly is not None:
            repitch_with_poly(written, poly, notes, upper=False)
        while len(harmonies) < 2:
            harmonies.append(blank())
        _merge_written(harmonies[1], written, wphr)
        data["stats"]["written_notes"] = data["stats"].get("written_notes", 0) + len(written)
    if harmonies:
        data["harmonies"] = harmonies
    write_json(Path(args.out), data)
    msg = f"{len(notes)} notas en {len(phrases)} frases"
    if data["stats"].get("written_notes"):
        msg += f" · {data['stats']['written_notes']} notas marcadas en la letra → otras voces"
    for k, h in enumerate(data.get("harmonies", [])):
        msg += f" · coros {k + 1}: {h['stats']['notes']} notas" if h["detected"] else f" · coros {k + 1}: no detectados"
    progress("notes", 100, msg)
    return data


# ── singers (is a second person singing lead lines?) ─────────────────────

SINGERS = {
    # ECAPA-TDNN (speechbrain, VoxCeleb) is the main voice-print; Resemblyzer is the fallback if it
    # cannot load. Measured mean cosine between the two clusters (lead.wav phrases):
    #   ECAPA: duets 0.23-0.30 (Amnesia, Diente Blanco, Chiquitita) vs solo 0.42-0.51
    #   Resemblyzer: duets 0.60-0.70 vs solo 0.76-0.84
    "max_inter_similarity": {"ecapa": 0.36, "resemblyzer": 0.72},
    "min_share": 0.2, "min_lines": 6,
    "min_phrase_s": 0.4,     # shorter phrases inherit the label of the previous line
    "switch_penalty": 0.5,   # Viterbi: cost (in z-units) of changing singer between consecutive lines
}


def _singer_embeddings(y, sr: int, segs: list, device: str):
    """(embeddings [n, d], model name). ECAPA first, Resemblyzer as fallback."""
    import numpy as np
    try:
        import torch
        from speechbrain.inference.speaker import EncoderClassifier
        from speechbrain.utils.fetching import LocalStrategy
        savedir = Path(os.environ.get("HF_HOME", str(Path.home() / ".cache" / "huggingface"))) / "speechbrain-ecapa"
        dev = "cuda:0" if device.startswith("cuda") else "cpu"
        # a local snapshot: speechbrain's own fetching of the weights takes no revision
        snap = verify.hf_snapshot("speechbrain/spkrec-ecapa-voxceleb")
        enc = EncoderClassifier.from_hparams(source=snap, overrides={"pretrained_path": snap}, savedir=str(savedir),
                                             run_opts={"device": dev}, local_strategy=LocalStrategy.COPY)
        out = []
        with torch.no_grad():
            for seg in segs:
                x = torch.from_numpy(np.ascontiguousarray(seg, dtype=np.float32)).unsqueeze(0).to(dev)
                out.append(enc.encode_batch(x).squeeze().cpu().numpy())
        return np.array(out), "ecapa"
    except Exception as e:  # noqa: BLE001
        emit(stage="warn", pct=0, msg=f"ECAPA no disponible ({e}); se usa Resemblyzer")
    from resemblyzer import VoiceEncoder
    enc = VoiceEncoder(device if device.startswith("cuda") else "cpu", verbose=False)
    return np.array([enc.embed_utterance(np.ascontiguousarray(seg, dtype=np.float32)) for seg in segs]), "resemblyzer"


def voice_prints(vocals: Path, phrases: list, device: str) -> dict:
    """
    {line: voice-print} for the editor, where the user says who sings a few lines and the rest are named by how alike
    they sound (SingerSamples.cs). Only ECAPA's: the limits there were measured with it.
    """
    y, _ = load_audio(vocals, SR_MODEL, mono=True)
    short = int(0.4 * SR_MODEL)
    segs, lines = [], []
    for p in phrases:
        a = int(p["start"] * SR_MODEL)
        seg = y[a:max(int(p["end"] * SR_MODEL), a + short)]
        if len(seg) >= short:
            segs.append(seg)
            lines.append(p["line"])
    if not segs:
        return {}
    E, model = _singer_embeddings(y, SR_MODEL, segs, device)
    return {str(l): [round(float(x), 4) for x in e] for l, e in zip(lines, E)} if model == "ecapa" else {}


def detect_singers(lead_path: Path, phrases: list, device: str, f0: dict | None = None, hints: dict | None = None, force: bool = False):
    """
    Are two different people singing the lead lines (a duet)?
      1. voice-print of every phrase of lead.wav (ECAPA-TDNN) + register (median / IQR of the f0 in
         semitones): each view centred and unit-normalised, concatenated → ward + 2-means;
      2. duet if the two clusters are clearly different voices (mean cosine of the voice-prints alone
         under the threshold) and both are big enough;
      3. lines are labelled by Viterbi over the z-scored margin to each centroid with a penalty for
         switching singer (singers usually alternate in blocks).
    Returns {"two_singers", "inter_similarity", "model", "lines": {line: 1|2}, "confidence": {line: 0..1},
             "counts": [a, b]}.
    """
    import numpy as np
    progress("singers", 0, "Comprobando si cantan dos personas…")
    y, sr = load_audio(lead_path, SR_MODEL, mono=True)
    segs, lines, regs, short = [], [], [], []
    hz = np.asarray(f0["hz"], dtype=np.float64) if f0 else None
    cf = np.asarray(f0["conf"], dtype=np.float64) if f0 else None
    hop = (f0["hop_ms"] / 1000.0) if f0 else HOP_MS / 1000.0
    for ph in phrases:
        a, b = int(ph["start"] * sr), int(ph["end"] * sr)
        seg = y[a:b]
        if len(seg) < sr * SINGERS["min_phrase_s"]:
            short.append(int(ph["line"]))
            continue
        segs.append(seg)
        lines.append(int(ph["line"]))
        if hz is not None:
            i0, i1 = int(ph["start"] / hop), int(ph["end"] / hop)
            h = hz[i0:i1][(cf[i0:i1] > 0.5) & (hz[i0:i1] > 0)]
            m = 69 + 12 * np.log2(h / 440.0) if len(h) else np.array([60.0])
            regs.append([float(np.median(m)) / 12.0, float(np.percentile(m, 75) - np.percentile(m, 25)) / 12.0])
    result = {"two_singers": False, "inter_similarity": 1.0, "model": "", "lines": {}, "confidence": {},
              "counts": [len(lines), 0], "forced": bool(force)}
    hints = {int(k): int(v) for k, v in (hints or {}).items() if int(v) in (1, 2)}

    def apply_hints(res):
        if not hints:
            return res
        for l, sgr in hints.items():
            res["lines"][l] = sgr
            res["confidence"][l] = 1.0
        res["counts"] = [sum(1 for v in res["lines"].values() if v == 1), sum(1 for v in res["lines"].values() if v == 2)]
        return res

    if len(lines) < SINGERS["min_lines"]:
        if force or hints:
            # the user says it is a duet: lines follow the hints, the rest goes to singer A
            all_lines = sorted({int(ph["line"]) for ph in phrases})
            result["lines"] = {l: hints.get(l, 1) for l in all_lines}
            result["confidence"] = {l: (1.0 if l in hints else 0.0) for l in all_lines}
            result["two_singers"] = True
            progress("singers", 100, "Dueto indicado por el usuario")
            return apply_hints(result)
        progress("singers", 100, "Pocas frases para comparar cantantes")
        return result
    E, model = _singer_embeddings(y, sr, segs, device)
    result["model"] = model
    En = E / (np.linalg.norm(E, axis=1, keepdims=True) + 1e-9)     # raw cosine space (for the decision)

    def unit(X):
        X = np.asarray(X, dtype=np.float64)
        X = X - X.mean(0)
        return X / (np.linalg.norm(X, axis=1, keepdims=True) + 1e-9)

    def kmeans2(X, init=None):
        from scipy.cluster.hierarchy import linkage, fcluster
        lab = init if init is not None else fcluster(linkage(X, method="ward"), 2, criterion="maxclust")
        for _ in range(30):
            if (lab == 1).sum() == 0 or (lab == 2).sum() == 0:
                break
            c1, c2 = X[lab == 1].mean(0), X[lab == 2].mean(0)
            new = np.where(X @ c1 >= X @ c2, 1, 2)
            if (new == lab).all():
                break
            lab = new
        return lab

    # 1. decision on the voice-prints alone
    Eu = unit(E)
    labE = kmeans2(Eu)
    if (labE == 1).sum() == 0 or (labE == 2).sum() == 0:
        progress("singers", 100, "Una sola voz principal")
        return result
    inter = float(np.mean(En[labE == 1] @ En[labE == 2].T))
    share = min(int((labE == 1).sum()), int((labE == 2).sum())) / len(lines)
    two = force or bool(hints) or (inter <= SINGERS["max_inter_similarity"][model] and share >= SINGERS["min_share"])
    result["inter_similarity"] = round(inter, 3)
    if not two:
        progress("singers", 100, f"Una sola voz principal (similitud {inter:.2f})")
        return result

    # 2. assignment: voice-print + register, Viterbi with a switching penalty
    X = np.hstack([Eu, unit(regs)]) if regs else Eu
    lab = kmeans2(X, init=labE.copy())
    if (lab == 1).sum() == 0 or (lab == 2).sum() == 0:
        lab = labE
    c1, c2 = X[lab == 1].mean(0), X[lab == 2].mean(0)
    z = X @ c1 - X @ c2
    z = z / (z.std() + 1e-9)
    lam = SINGERS["switch_penalty"]
    n = len(z)
    score = np.zeros((n, 2))
    back = np.zeros((n, 2), dtype=int)
    score[0] = [z[0], -z[0]]
    for i in range(1, n):
        for k, e in enumerate((z[i], -z[i])):
            stay, sw = score[i - 1, k], score[i - 1, 1 - k] - lam
            back[i, k] = k if stay >= sw else 1 - k
            score[i, k] = max(stay, sw) + e
    vit = np.zeros(n, dtype=int)
    vit[-1] = int(np.argmax(score[-1]))
    for i in range(n - 1, 0, -1):
        vit[i - 1] = back[i, vit[i]]
    lab = vit + 1
    if (lab == 1).sum() == 0 or (lab == 2).sum() == 0:
        lab = np.where(z >= 0, 1, 2)

    # singer A = whoever sings first
    first = int(lab[0])
    labels = {int(l): (1 if int(k) == first else 2) for l, k in zip(lines, lab)}
    confidence = {int(l): round(float(min(1.0, abs(zz) / 1.5)), 2) for l, zz in zip(lines, z)}
    for l in short:   # too short to judge: same singer as the previous line
        prev = [k for k in labels if k < l]
        labels[l] = labels[max(prev)] if prev else 1
        confidence[l] = 0.0
    counts = [sum(1 for v in labels.values() if v == 1), sum(1 for v in labels.values() if v == 2)]
    result.update({"two_singers": True, "lines": labels, "confidence": confidence, "counts": counts})
    if hints:
        # V1: / V2: prefixes are the truth: relabel so the hinted lines match, then apply them
        agree = sum(1 for l, sgr in hints.items() if labels.get(l) == sgr)
        if agree * 2 < len(hints):
            labels = {l: 3 - v for l, v in labels.items()}
            result["lines"] = labels
        apply_hints(result)
        counts = result["counts"]
    progress("singers", 100, f"Dos cantantes ({counts[0]} + {counts[1]} frases, similitud {inter:.2f})")
    return result


# ── a man and a woman: each singer from their own stem (duet.py) ──

def hear_pair(vocals: Path, work: Path, device: str, pitch_model: str = "full") -> dict | None:
    """The man's stem and the woman's with their pitch, or None when the song is not sung by a man and a woman."""
    import duet
    male, female = work / "male.wav", work / "female.wav"
    manifest, sig = work / "male.json", f"{file_sig(vocals)}|{duet.GENDER_MODEL}"
    if male.exists() and female.exists() and manifest.exists() and read_json(manifest).get("sig") == sig:
        progress("karaoke", 100, "Hombre y mujer ya separados (caché)")
    else:
        progress("karaoke", 0, "Cargando el modelo que separa hombre y mujer…")
        duet.split_voices(vocals, male, female, Path(os.environ.get("MLE_UVR_DIR") or (AI_ROOT / "uvr")), lambda p, m: progress("karaoke", p, m))
        write_json(manifest, {"sig": sig})
        progress("karaoke", 100, "Hombre y mujer separados")
        if device.startswith("cuda"):
            import torch
            torch.cuda.empty_cache()
    f0 = {}
    for name, wav in (("male", male), ("female", female)):
        out = work / f"f0_{name}.json"
        cmd_pitch(argparse.Namespace(inp=str(wav), out=str(out), model=pitch_model, device=device))
        f0[name] = read_json(out)
    progress("singers", 0, "Escuchando quién canta…")
    listen = lambda: duet.Heard(duet.load16(vocals), duet.load16(male), duet.load16(female), f0["male"], f0["female"],
                                lambda segs: _singer_embeddings(None, SR_MODEL, segs, device)[0])
    heard = listen()
    spans = duet.crossed(heard) if heard.is_pair() else []
    if spans:                                               # copies: the separation stays as it came for the next time
        import shutil
        fixed = work / "man_x.wav", work / "woman_x.wav"
        for a, b in zip((male, female), fixed):
            shutil.copyfile(a, b)
        import copy
        before = heard, male, female, copy.deepcopy(f0)
        male, female = fixed
        duet.uncross(spans, male, female, f0)
        heard = listen()
        if not heard.is_pair() or heard.similarity > before[0].similarity + 0.02:    # exchanged, they sound more like each other: they were right
            heard, male, female, f0 = before
    if not heard.is_pair():
        progress("singers", 100, f"No parecen un hombre y una mujer (parecido {heard.similarity:.2f})")
        return None
    return {"heard": heard, "stems": {duet.MAN: male, duet.WOMAN: female}, "f0": {duet.MAN: f0["male"], duet.WOMAN: f0["female"]}}


def main_with_own(data: dict, voices: list, n_lines: int, extra: dict):
    """V0 of a duet: the words of one singer alone as heard on their stem, and what the lyrics did not say, where they fit."""
    key = lambda x: (x["line"], x["word"])
    of: dict = {}
    for v in voices:
        for x in v["notes"]:
            of.setdefault(key(x), []).append((v["singer"], x))
    free = lambda notes, rest: all(min(x["end"], y["end"]) - max(x["start"], y["start"]) < 0.03 for x in notes for y in rest)
    for k in {key(x) for x in data["notes"]}:
        got = of.get(k, [])
        if not got or len({n for n, _ in got}) != 1:
            continue
        notes, rest = [dict(x) for _, x in got], [y for y in data["notes"] if key(y) != k]
        a, b = min(x["start"] for x in notes), max(x["end"] for x in notes)
        before = [y for y in data["notes"] if key(y) == k]
        # the same neighbours before and after, and nobody under it
        if free(notes, rest) and sum(y["start"] < a for y in rest) == sum(y["start"] < before[0]["start"] for y in rest):
            data["notes"] = sorted(rest + notes, key=lambda x: x["start"])
    for one in sorted(set(extra.values())):
        notes = [dict(x) for k in sorted(extra) if extra[k] == one for _, x in of.get(k, [])]
        if notes and free(notes, data["notes"]):
            data["notes"] = sorted(data["notes"] + notes, key=lambda x: x["start"])
    # the phrases hold their notes; a new line has one of its own where it does not fall inside another
    span: dict = {}
    for x in data["notes"]:
        a, b = span.get(x["line"], (x["start"], x["end"]))
        span[x["line"]] = (min(a, x["start"]), max(b, x["end"]))
    text = {p["line"]: p["text"] for p in data["phrases"]}
    phrases: list = []
    for li, (a, b) in sorted(span.items(), key=lambda z: z[1][0]):
        words = " ".join(x["text"] for x in data["notes"] if x["line"] == li and x["text"] != "+").replace("- ", "")
        if phrases and a < phrases[-1]["end"] - 0.06 and li >= n_lines:
            continue
        if phrases:
            phrases[-1]["end"] = round(min(phrases[-1]["end"], a), 3)
        phrases.append({"start": round(max(0.0, a - 0.05, phrases[-1]["end"] if phrases else 0.0), 3), "end": round(b + 0.05, 3), "line": li, "text": text.get(li, words)})
    data["phrases"] = [p for p in phrases if p["end"] > p["start"]]
    data["stats"]["notes"], data["stats"]["phrases"] = len(data["notes"]), len(data["phrases"])


def duet_voices(data: dict, aligned: dict, pair: dict, vocals: Path, f0_all: dict, work: Path, device: str, engine: str, hints: dict | None = None):
    """
    data["duet"]: the notes and phrases of each singer, heard on their own stem: the words they sing alone and
    the ones both sing, each with their own pitch. Also data["singers"] (who has each line), as detect_singers.
    """
    import copy
    import duet
    import duet_words
    twice = duet_words.doubled(aligned, data["notes"])
    if twice:
        aligned = copy.deepcopy(aligned)
        for li, wi in twice:
            aligned["lines"][li]["words"][wi]["chars"] = []
        data["notes"] = [x for x in data["notes"] if (x["line"], x["word"]) not in twice]
    told = {}
    for x in data["notes"]:
        if x.get("both"):
            told[(x["line"], x["word"])] = 3
        elif x.get("singer") in (1, 2):
            told[(x["line"], x["word"])] = x["singer"]
    who, sure, first = duet.who_sings(pair["heard"], data["notes"], told)
    held = duet.held_through(pair["heard"], data["notes"], who)
    duet.loose_joins(data["notes"], who)
    lent = duet.together(pair["heard"], data["notes"], who, told)
    import duet_said
    said: dict = {duet.MAN: {}, duet.WOMAN: {}}

    def read(stems: dict):
        """Who says what by its letters, on these stems. → whether something changed"""
        was = dict(who)
        try:
            reader = duet_words.Reader({g: duet.load16(p) for g, p in stems.items()}, aligned["model"], device)
            for g, placed in duet_said.share_out(pair["heard"], reader, aligned, who, told).items():
                said[g].update({k: duet_said.together_letters(x) for k, x in placed.items()})
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"No se pudo leer quién dice cada palabra ({e}); se queda como estaba")
        return was != who

    read(pair["stems"])
    for turn in range(2):
        masks = duet.alone(duet.words_of(data["notes"]), who, pair["heard"].n)
        for g, a, b in held:                                    # the other one does not sing alone there
            masks[1 - g][int(a / duet.HOP):int(b / duet.HOP)] = False
        over = duet.handed_over(pair["heard"], data["notes"], who) + duet.strays(pair["heard"], data["notes"], who)
        # where they answer each other over the other's words, each stem as it came: the times of the whole voice are not theirs
        cross = duet_said.crossing(said, aligned, who)
        over = [z for z in over if not any(z[1] < b and a < z[2] for a, b in cross)]
        for a, b in cross:
            for o in masks:
                masks[o][int(a / duet.HOP):int(b / duet.HOP)] = False
        for g, a, b, _ in over:
            for o in masks:
                masks[o][int(a / duet.HOP):int(b / duet.HOP)] = o == g
        for g, z in duet.still_sounding(pair["heard"], masks, who, duet.words_of(data["notes"]), f0_all).items():
            masks[g][:len(z)] &= ~z
        stems, f0 = duet.own_stems(vocals, pair["stems"], pair["f0"], f0_all, masks, work, over, pair["heard"],
                                   duet.said_alone(duet.words_of(data["notes"]), who, pair["heard"].n), lent)
        if turn or not read(stems):                         # and again without what leaks from one stem into the other
            break
    f0 = {g: duet.bridge_f0(x) for g, x in f0.items()}
    lost: list = []
    masks = {g: masks[g][:len(lent[g])] | lent[g][:len(masks[g])] for g in masks}
    try:
        own = duet_words.own_words(duet.heard_alone(pair["heard"], f0_all, masks), data, aligned, who, {g: duet.load16(p) for g, p in stems.items()},
                                   data["lang"], device, pair["heard"], over, said, lost)
    except Exception as e:  # noqa: BLE001
        emit(stage="warn", pct=0, msg=f"No se pudo leer la letra en la voz de cada uno ({e}); se queda donde estaba")
        own = {g: {**aligned, "lines": [{**line, "words": [{**w, "part": "lead", "paren": False} if who.get((li, wi)) in (g, duet.BOTH) else {**w, "chars": []}
                                                           for wi, w in enumerate(line["words"])]} for li, line in enumerate(aligned["lines"])]} for g in (duet.MAN, duet.WOMAN)}
    for g, a, b, m0, m1 in lost:
        duet.fill(f0[g], a, b, m0, m1)
    not_theirs = duet.unleak(pair["heard"], f0, own, who)
    for g in stems:
        quiet = [(a, b) for o, a, b, p in not_theirs if o == g and p is None]
        if quiet:
            duet.mute(stems[g], quiet)
    for g, a, b in duet.hidden(pair["heard"], own, who):
        duet.lift(stems[g], pair["stems"][g], f0[g], pair["f0"][g], a, b)
    voices = []
    for number in (1, 2):
        g = first[number]
        notes, phrases = build_notes(f0[g], own[g], data["lang"], which="lead")
        one = {"notes": notes, "phrases": phrases, "stats": {}}
        if engine == "charter" and notes:
            folder = work / ("duet_man" if g == duet.MAN else "duet_woman")
            folder.mkdir(exist_ok=True)
            one = charter_refine(one, stems[g], folder, device, None)
            duet.one_octave(one["notes"], f0[g])
        duet.their_pitch(one["notes"], [z[1:] for z in not_theirs if z[0] == g], f0[g])
        duet.stray_pitch(one["notes"], f0[g])
        for x in one["notes"]:
            x["part"], x["singer"] = "both" if who[(x["line"], x["word"])] == duet.BOTH else "lead", number
        voices.append({"singer": number, "who": "man" if g == duet.MAN else "woman", "notes": one["notes"], "phrases": phrases})
    duet.cut_tails({first[v["singer"]]: v["notes"] for v in voices}, who)
    duet.same_start({first[v["singer"]]: v["notes"] for v in voices})
    duet.same_end({first[v["singer"]]: v["notes"] for v in voices}, who, f0)
    main_with_own(data, voices, len(aligned["lines"]), {(li, wi): w["extra"] for li, line in enumerate(own[duet.MAN]["lines"]) for wi, w in enumerate(line["words"]) if w.get("extra")})
    data["duet"] = voices
    number_of = {first[1]: 1, first[2]: 2}
    lines, conf, both_lines = {}, {}, []
    for li in sorted({k[0] for k in who}):
        ks = [k for k in who if k[0] == li]
        n = {c: sum(who[k] == c for k in ks) for c in (duet.MAN, duet.WOMAN, duet.BOTH)}
        solo = duet.MAN if n[duet.MAN] > n[duet.WOMAN] else duet.WOMAN if n[duet.WOMAN] > n[duet.MAN] else first[1]
        lines[li] = 3 if n[duet.BOTH] * 2 > len(ks) else number_of[solo]
        conf[li] = round(float(np.mean([sure.get(k, 0.5) for k in ks])), 2)
        if lines[li] == 3:
            both_lines.append(li)
    for x in data["notes"]:
        c = who.get((x["line"], x["word"]))
        if c is not None:
            x["singer"] = 3 if c == duet.BOTH else number_of[c]
    counts = [sum(1 for v in lines.values() if v == k) for k in (1, 2)]
    data["singers"] = {"two_singers": True, "inter_similarity": round(pair["heard"].similarity, 3), "model": "duet", "lines": lines,
                       "confidence": conf, "counts": counts, "both": both_lines, "forced": False}
    progress("singers", 100, f"Hombre y mujer: {counts[0]} + {counts[1]} frases, {len(both_lines)} de los dos")


# ── run (everything) ─────────────────────────────────────────────────────

def charter_refine(data: dict, vocals: Path, work: Path, device: str, hints: dict | None = None, recut: bool = True) -> dict:
    """
    Same job as SOME, with the own vocal model (vocal_charter.py, trained on the official PART VOCALS
    of the library): it hears the stem and writes the melody as a charter does. Cached per stem.
    """
    import vocal_charter
    import vocal_some
    import hashlib
    cache, cache_p = work / "charter_notes.json", work / "charter_probs.npz"
    sylls = vocal_charter.syllables_of(data["notes"])          # where the lyrics put each syllable
    import hints as hn
    sig = (f"{file_sig(vocals)}|{vocal_charter.model_sig()}|"
           f"{hashlib.sha1(json.dumps(sylls).encode()).hexdigest()[:16]}|{hn.sig(hints)}")
    probs: list = []
    each: list = []
    if cache.exists() and cache_p.exists() and read_json(cache).get("sig") == sig:
        with np.load(cache_p) as z:
            if "E" in z.files:                                 # older caches do not say what each model heard
                probs = [z["P"].astype(np.float32), z["O"].astype(np.float32)]
    if probs:
        heard = read_json(cache)["notes"]
        progress("notes", 96, "Notas del modelo propio (caché)")
    else:
        progress("notes", 92, "Escuchando la melodía nota a nota (modelo propio)…")
        heard = vocal_charter.transcribe(vocals, device, sylls, hints if hn.any_hint(hints) else None, probs, each)
        cache.unlink(missing_ok=True)
        np.savez_compressed(cache_p, P=probs[0].astype(np.float16), O=probs[1].astype(np.float16), E=np.stack(each).astype(np.float16))
        write_json(cache, {"sig": sig, "notes": heard})
    before = len(data["notes"])
    data["notes"] = vocal_some.refine_with_some(data["notes"], [n for n in heard if not n.get("talky")], split=True)
    moved = snap_onsets(data, heard)
    if recut:
        data["notes"] = vocal_charter.recut(data["notes"], *probs)
    data["stats"]["notes"] = len(data["notes"])
    data["stats"]["charter"] = {"heard": len(heard), "added": len(data["notes"]) - before, "snapped": moved}
    progress("notes", 100, f"Melodía afinada con el modelo propio: {len(data['notes']) - before} notas de melisma añadidas")
    return data


def harmony_refine(data: dict, vocals: Path, work: Path, device: str, voices: int, hints: dict | None = None) -> bool:
    """
    The automatic V2 (and V3 with three voices) from the own harmony model (harmony_charter.py, trained on
    the official HARM2 / HARM3 of the library): it hears the whole vocal track knowing the melody and
    writes what the other voices sing on each syllable, and where they sing alone. Notes written with
    marks in the lyrics stay as they are. Returns False when the model is not there (the polyphonic
    analysis stays).
    """
    import hashlib
    try:
        import harmony_charter as hc
    except Exception:  # noqa: BLE001
        return False
    if not hc.available() or voices < 2:
        return False
    lead = [x for x in data["notes"] if str(x.get("text", "")) != ""]
    if not lead:
        return False
    key = hashlib.sha1(json.dumps([(x["start"], x["end"], x["midi"], x["text"]) for x in lead]).encode()).hexdigest()[:16]
    cache = work / "harmony_notes.json"
    import hints as hn
    sig = f"{file_sig(vocals)}|{file_sig(hc.MODEL_DIR / 'harmony_charter.pt')}|{key}|{hn.sig(hints)}"
    if cache.exists() and read_json(cache).get("sig") == sig:
        h = read_json(cache)["h"]
        progress("notes", 98, "Armonías del modelo propio (caché)")
    else:
        progress("notes", 97, "Escuchando las armonías (modelo propio)…")
        h = hc.harmonize(vocals, lead, device, hints=hints if hn.any_hint(hints) else None)
        write_json(cache, {"sig": sig, "h": h})

    by_time = sorted(lead, key=lambda x: x["start"])
    starts = [x["start"] for x in by_time]

    def as_note(z):
        import bisect
        i = bisect.bisect_right(starts, z["start"] + 1e-6) - 1
        src = by_time[i] if z.get("lead") and i >= 0 else None
        talky = z.get("talky") and src is not None
        text = (src["text"] if src else "")
        if talky and text and not text.endswith(("#", "^")):
            text += "#"
        return {"start": z["start"], "end": z["end"], "midi": int(z["midi"]), "text": text,
                "line": src["line"] if src else -1, "word": src.get("word", -1) if src else -1,
                "conf": 0.9, "score": 0.0, "part": "auto", "review": "" if src else "sin letra"}

    harmonies = data.setdefault("harmonies", [])
    for k, name in enumerate(("v2", "v3")):
        if k == 1 and voices < 3:
            break
        while len(harmonies) <= k:
            harmonies.append({"detected": True, "coverage": 0.0, "model": "lyrics", "median_midi": 60.0,
                              "notes": [], "phrases": [], "stats": {"notes": 0, "with_text": 0, "extra": 0}})
        hz = harmonies[k]
        written = [x for x in hz["notes"] if x.get("part") != "auto"]
        auto = [as_note(z) for z in h[name]
                if not any(z["start"] < w["end"] and z["end"] > w["start"] for w in written)]
        notes = sorted(written + auto, key=lambda x: x["start"])
        for j in range(1, len(notes)):
            if notes[j - 1]["end"] > notes[j]["start"]:
                notes[j - 1]["end"] = notes[j]["start"]
        notes = [x for x in notes if x["end"] - x["start"] >= 0.03]
        hz["notes"] = notes
        hz["detected"] = len(auto) >= 8 or bool(written)
        hz["model"] = "harmony-charter"
        if notes and not hz.get("phrases"):
            hz["phrases"] = data["phrases"]
        pitched = [x["midi"] for x in notes] or [60]
        hz["median_midi"] = float(np.median(pitched)) if np is not None else 60.0
        with_text = sum(1 for x in notes if x["text"])
        hz["stats"] = {"notes": len(notes), "with_text": with_text, "extra": len(notes) - with_text, "auto": len(auto)}
    data["models"]["harmony"] = "harmony-charter"
    msg = " · ".join(f"V{k + 2}: {harmonies[k]['stats'].get('auto', 0)} notas" for k in range(min(len(harmonies), 2 if voices >= 3 else 1)))
    progress("notes", 100, f"Armonías del modelo propio — {msg}")
    return True


SNAP_S = 0.10


def snap_onsets(data: dict, heard: list, win: float = SNAP_S) -> int:
    """
    The syllable starts come from the lyrics alignment (CTC, ±30 ms); the own model hears where each
    note really starts. Each syllable (not its «+» notes) moves to the nearest heard start within
    ±100 ms, never before the previous note's end nor past its own end. Bench (7 songs, stem): mean
    onset error 33 → 23 ms, notes F1 0.649 → 0.655; on the mix 35 → 25 ms, 0.625 → 0.634.
    """
    import bisect
    ons = sorted(float(n["start"]) for n in heard)
    if not ons:
        return 0
    notes = data["notes"]
    moved = 0
    prev_end = None
    for i, n in enumerate(notes):
        s, e = float(n["start"]), float(n["end"])
        orig_end = e
        if not str(n.get("text", "")).startswith("+"):
            k = bisect.bisect_left(ons, s - win)
            best = None
            while k < len(ons) and ons[k] <= s + win:
                if best is None or abs(ons[k] - s) < abs(best - s):
                    best = ons[k]
                k += 1
            if best is not None and best != s and (prev_end is None or best >= prev_end - 0.001) and best < e - 0.03:
                n["start"] = round(best, 3)
                moved += 1
                if i > 0 and float(notes[i - 1]["end"]) > best:
                    notes[i - 1]["end"] = round(best, 3)
        prev_end = orig_end
    # a phrase starts with its first note
    for ph in data.get("phrases", []):
        firsts = [float(n["start"]) for n in notes if n.get("line") == ph.get("line") and n.get("part", "lead") == "lead"]
        if firsts and min(firsts) < float(ph["start"]):
            ph["start"] = round(min(firsts), 3)
    return moved


def notes_engine(args) -> str:
    """some | charter | crepe; «auto» = the own model when it is installed, else SOME."""
    m = getattr(args, "notes_model", "auto") or "auto"
    if m == "auto":
        try:
            import vocal_charter
            return "charter" if vocal_charter.available() else "some"
        except Exception:  # noqa: BLE001
            return "some"
    return m


def some_refine(data: dict, vocals: Path, work: Path, device: str) -> dict:
    """
    The lead voice's pitch from SOME (openvpi): the lyrics still decide which syllable goes when, SOME
    hears which note each one is and where a held syllable moves to another note (the extra notes
    become "+"). Bench (tools/bench/vocals.py, 7 songs, official PART VOCALS): the right melody 62 %
    of the sung time with CREPE per syllable → 67 % with SOME. Cached per stem in the work dir.
    """
    import vocal_some
    cache = work / "some_notes.json"
    sig = f"{file_sig(vocals)}|some-0119"
    if cache.exists() and read_json(cache).get("sig") == sig:
        some = read_json(cache)["notes"]
        progress("notes", 96, "Notas de SOME (caché)")
    else:
        progress("notes", 92, "Escuchando la melodía nota a nota (SOME)…")
        some = vocal_some.transcribe(vocals, Path(os.environ.get("MLE_SOME_DIR") or (AI_ROOT / "some")), device)
        write_json(cache, {"sig": sig, "notes": some})
    before = len(data["notes"])
    data["notes"] = vocal_some.refine_with_some(data["notes"], some, split=True)
    data["stats"]["notes"] = len(data["notes"])
    data["stats"]["some"] = {"heard": len(some), "added": len(data["notes"]) - before}
    progress("notes", 100, f"Melodía afinada con SOME: {len(data['notes']) - before} notas de melisma añadidas")
    return data


def cmd_run(args):
    work = Path(args.workdir)
    work.mkdir(parents=True, exist_ok=True)
    audio = Path(args.audio)
    if not audio.exists():
        fail(f"No existe el audio: {audio}")
    lyrics_path = Path(args.lyrics)
    if not lyrics_path.exists() and not args.align_json:
        fail(f"No existe la letra: {lyrics_path}")
    t0 = time.time()
    device = pick_device(args.device)

    if args.is_vocals:
        vocals = audio
        source = "vocals"
    else:
        vocals = work / "vocals.wav"
        ns = argparse.Namespace(inp=str(audio), out=str(vocals), model=args.sep_model, device=device)
        cmd_separate(ns)
        source = "separated"
    full_vocals = vocals    # lead + backing voices: what the harmony model hears

    arrangement = getattr(args, "arrangement", "auto") or "auto"
    harmony_mode = getattr(args, "harmony_mode", "poly") or "poly"
    poly = None
    voices = 3 if args.voices >= 3 else 2 if args.voices == 2 or args.harmony else 1
    if arrangement == "solo":
        voices = 1
    elif arrangement in ("duet-alt", "duet-harm", "coros"):
        voices = max(voices, 2)
    elif arrangement == "trio":
        voices = 3
    lyrics_text = lyrics_path.read_text(encoding="utf-8-sig") if lyrics_path.exists() else ""
    marks = lyric_parts(lyrics_text) - {"lead"} if lyrics_text else set()
    import hints as hn
    hints_text = ""
    if getattr(args, "hints", None) and Path(args.hints).exists():
        hints_text = Path(args.hints).read_text(encoding="utf-8-sig")      # the window's options, same syntax
    hints = hn.parse_hints("\n".join((lyrics_text, hints_text)))      # «// rango: …», «// V2: arriba» (hints.py)
    if hn.any_hint(hints):
        emit(stage="hints", pct=0, msg=f"Pistas de la letra: {hn.describe(hints)}")
    if marks and voices < 2:
        voices = 2          # marked words need the second voice's stem
    if arrangement == "duet-harm":
        # a harmonised duet: the second voice sings along most of the time — be generous
        HARM["cover"], HARM["db"] = 0.3, -32.0
    f0_backs = []
    backing2 = None
    mixed = full_vocals
    by_voice = (getattr(args, "singers", "auto") or "auto") == "voice"
    # a man and a woman: each one has a stem of their own, and the backing vocals are only split off when wanted
    pair = None
    if arrangement == "duet-alt" and not marks & {"over", "over3"}:
        try:
            pair = hear_pair(full_vocals, work, device, args.pitch_model)
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"No se pudo separar la voz del hombre y la de la mujer ({e}); el dueto se reparte como antes")
    if voices >= 2 and not (pair and by_voice):
        lead, backing = work / "lead.wav", work / "backing.wav"
        cmd_karaoke(argparse.Namespace(inp=str(vocals), lead=str(lead), backing=str(backing),
                                       model=args.karaoke_model, device=device))
        f0b_path = work / "f0_backing.json"
        cmd_pitch(argparse.Namespace(inp=str(backing), out=str(f0b_path), model=args.pitch_model, device=device))
        f0_backs.append(read_json(f0b_path))
        if harmony_mode == "poly":
            poly_path = work / "poly_backing.npz"
            poly_sig = f"{file_sig(backing)}|basic-pitch|{POLY_VERSION}"
            poly_manifest = work / "poly_backing.sig.json"
            if not (poly_path.exists() and poly_manifest.exists() and read_json(poly_manifest).get("sig") == poly_sig):
                poly_path.unlink(missing_ok=True)
                progress("pitch", 0, "Analizando las voces de los coros (polifónico)…")
                poly = poly_pitch(backing, poly_path)
                write_json(poly_manifest, {"sig": poly_sig})
                progress("pitch", 100, "Voces de los coros analizadas")
            else:
                poly = poly_pitch(backing, poly_path)
                progress("pitch", 100, "Voces de los coros ya analizadas (caché)")
        if voices == 3 and harmony_mode != "poly":
            # a third voice: split the backing again (the separator pulls the most prominent voice out
            # of what is left); the harmonic-salience sketch is the fallback
            f0b2_path = work / "f0_backing2.json"
            try:
                b_lead, b_rest = work / "backing_lead.wav", work / "backing_rest.wav"
                cmd_karaoke(argparse.Namespace(inp=str(backing), lead=str(b_lead), backing=str(b_rest),
                                               model=args.karaoke_model, device=device))
                f0b1_path = work / "f0_backing1.json"
                cmd_pitch(argparse.Namespace(inp=str(b_lead), out=str(f0b1_path), model=args.pitch_model, device=device))
                cmd_pitch(argparse.Namespace(inp=str(b_rest), out=str(f0b2_path), model=args.pitch_model, device=device))
                f0_backs = [read_json(f0b1_path), read_json(f0b2_path)]
                backing2 = b_rest
                progress("pitch", 100, "Tercera voz: coros separados otra vez")
            except Exception as e:  # noqa: BLE001
                emit(stage="warn", pct=0, msg=f"No se pudo separar la tercera voz ({e}); se estima por saliencia")
                f0_backs = [f0_backs[0], pitch_second_voice(backing, f0_backs[0], f0b2_path)]
        vocals = lead
    # The words and the melody are looked for in the whole vocal track: the separator hands sung-together
    # choruses to the backing stem, and there the lead stem has nothing to find. 12 other songs with
    # harmonies, with recut: lead onsets F1 0.69 → 0.74, melody 0.65 → 0.74, V2 0.17 → 0.20, V3 0.08 → 0.13
    # (worst song: V2 −0.04). Two singers taking turns and
    # words with marks keep the stem of each voice.
    melody = full_vocals if pair or voices >= 2 and arrangement != "duet-alt" and not marks else vocals
    f0_path = work / ("f0_lead.json" if vocals != full_vocals else "f0.json")
    cmd_pitch(argparse.Namespace(inp=str(vocals), out=str(f0_path), model=args.pitch_model, device=device))
    if args.align_json:
        align_path = Path(args.align_json)
        if not align_path.exists():
            fail(f"No existe la alineación: {align_path}")
        progress("align", 100, "Tiempos de la letra tomados del chart")
    else:
        align_src, align_name = melody, ("align_lead.json" if melody != full_vocals else "align.json")
        main_parts = None
        if voices >= 2 and marks:
            # the plain words, [both] and (…) coros follow each other in time: one pass on the mixed stem;
            # {over} / {3: over} words sound at the same time as the lead: their own pass on the backing stem
            align_src, align_name = mixed, "align_mixed.json"
            main_parts = {"lead", "both", "backing"}
            progress("align", 0, "La letra lleva marcas: se alinea sobre la voz completa")
        align_path = work / align_name
        cmd_align(argparse.Namespace(inp=str(align_src), out=str(align_path), lyrics=str(lyrics_path),
                                     lang=args.lang, model=args.align_model, device=device, parts=main_parts))
        extras = []
        if marks & {"over", "over3"}:
            main_aligned = read_json(align_path)
            jobs = over_jobs(main_aligned, marks)
            j2 = [j for j in jobs if "over" in j[1]]
            j3 = [j for j in jobs if "over3" in j[1]]
            if j2:
                over_path = work / "align_over.json"
                cmd_align(argparse.Namespace(inp=str(backing), out=str(over_path), lyrics=str(lyrics_path),
                                             lang=args.lang, model=args.align_model, device=device, parts={"over"}, jobs=j2))
                extras.append(read_json(over_path))
            if j3:
                over3_path = work / "align_over3.json"
                cmd_align(argparse.Namespace(inp=str(backing2 or backing), out=str(over3_path), lyrics=str(lyrics_path),
                                             lang=args.lang, model=args.align_model, device=device, parts={"over3"}, jobs=j3))
                extras.append(read_json(over3_path))
        if extras:
            merged = merge_aligned(read_json(align_path), *extras)
            align_path = work / "align_merged.json"
            write_json(align_path, merged)
        if arrangement == "duet-alt" and not pair:
            # two singers at once: the words the sequential pass had to cram in are re-aligned on each
            # stem inside their line's window; the placement that scores best (and fits) wins
            main_aligned = read_json(align_path)
            segs = squeezed_segments(main_aligned)
            if segs:
                progress("align", 0, f"Dueto: {len(segs)} tramos cantados a la vez; se vuelven a alinear por pista")
                cands = []
                for stem_name, stem_path in (("lead", lead), ("backing", backing)):
                    jobs = [(li, {part}, a, b) for li, part, run, a, b in segs]
                    cand_path = work / f"align_dual_{stem_name}.json"
                    cmd_align(argparse.Namespace(inp=str(stem_path), out=str(cand_path), lyrics=str(lyrics_path),
                                                 lang=args.lang, model=args.align_model, device=device, parts=None, jobs=jobs))
                    cands.append((stem_name, read_json(cand_path)))
                n_rep = replace_words(main_aligned, cands, segs)
                align_path = work / "align_duet.json"
                write_json(align_path, main_aligned)
                progress("align", 100, f"Dueto: {n_rep} de {len(segs)} tramos recolocados")
    out = Path(args.out) if args.out else work / "vocalai.json"
    f0_melody = f0_path
    if vocals != full_vocals and melody == full_vocals:
        f0_melody = work / "f0.json"
        cmd_pitch(argparse.Namespace(inp=str(melody), out=str(f0_melody), model=args.pitch_model, device=device))
    data = cmd_notes(argparse.Namespace(f0=str(f0_melody), align=str(align_path), out=str(out)), source=source,
                     f0_backs=f0_backs, arrangement=arrangement, poly=poly, voices=voices, f0_lead=read_json(f0_path),
                     by_voice=by_voice, pair=pair is not None)
    data["audio"] = str(audio)      # what it was made from (learning from the user's corrections reads it)
    write_json(out, data)
    engine = notes_engine(args)
    if engine == "charter":
        try:
            # with marks or two singers taking turns the words overlap and come from several stems
            data = charter_refine(data, melody, work, device, hints, recut=not marks and (pair is not None or arrangement != "duet-alt"))
            write_json(out, data)
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"El modelo propio no pudo afinar las notas ({e}); se usa SOME")
            engine = "some"
    if engine == "some":
        try:
            data = some_refine(data, melody, work, device)
            write_json(out, data)
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"SOME no pudo afinar las notas ({e}); se quedan las de CREPE")
    if hints.get("range"):
        # whatever engine wrote the melody, a note an octave off the singer's range moves into it
        moved = hn.fold_into_range(data["notes"], hints["range"])
        data["stats"]["range_folded"] = moved
        write_json(out, data)
    import octaves

    def octave_check():
        try:
            n = octaves.review(data, work, f0_melody, melody, hints.get("range"))
            write_json(out, data)
            if n:
                progress("notes", 100, f"Octava corregida en {n} {'nota' if n == 1 else 'notas'}")
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"No se pudo comprobar la octava de las notas ({e})")
    octave_check()          # before the harmonies and the singers of a duet, which start from the melody
    if hn.any_hint(hints):
        data["hints"] = hn.describe(hints)
        write_json(out, data)
    # the automatic harmonies from the own model (not in a duet that takes turns: there V1 / V2 are the singers)
    if voices >= 2 and arrangement != "duet-alt" and getattr(args, "harmony_model", "auto") != "poly":
        try:
            if harmony_refine(data, full_vocals, work, device, voices, hints):
                write_json(out, data)
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"El modelo de armonías no pudo correr ({e}); se quedan las del análisis polifónico")
    if pair:
        duet_voices(data, read_json(align_path), pair, full_vocals, read_json(f0_melody), work, device, engine, hints)
        write_json(out, data)
    singers_mode = getattr(args, "singers", "auto") or "auto"
    if arrangement == "duet-alt":
        singers_mode = "force"
    elif arrangement in ("solo", "duet-harm", "trio", "coros"):
        singers_mode = "off"
    if voices >= 2 and singers_mode != "off" and not pair:
        try:
            data["singers"] = detect_singers(vocals, data["phrases"], device, f0=read_json(f0_path),
                                             hints=singer_hints(lyrics_text, duet=arrangement == "duet-alt" and not by_voice), force=singers_mode == "force")
            write_json(out, data)
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"No se pudo comprobar si cantan dos personas: {e}")
    if (data.get("singers") or {}).get("two_singers"):
        try:
            data["singers"]["prints"] = voice_prints(full_vocals, data["phrases"], device)
            write_json(out, data)
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"No se pudieron guardar las voces de cada línea ({e})")
    octave_check()          # and what the rest wrote, whatever engine it was
    try:
        # last of all, on the final notes: the slides go up or down in a line instead of jumping
        import slides
        if slides.apply(data, work):
            write_json(out, data)
    except Exception as e:  # noqa: BLE001
        emit(stage="warn", pct=0, msg=f"Los slides se quedan sin pendiente ({e})")
    emit(done=True, out=str(out), notes=data["stats"]["notes"], phrases=data["stats"]["phrases"],
         review=data["stats"]["review"], seconds=round(time.time() - t0, 1), device=device,
         harmonies=[h["stats"] for h in data.get("harmonies", [])])


# ── songs from a link (YouTube / YouTube Music / Spotify) ──

def cmd_url(args):
    if args.check:
        missing = []
        for mod in ("yt_dlp", "imageio_ffmpeg"):
            try:
                __import__(mod)
            except Exception:  # noqa: BLE001
                missing.append(mod)
        version = ""
        if "yt_dlp" not in missing:
            from yt_dlp.version import __version__ as version
        emit(done=True, ok=not missing, missing=missing, version=version)
        return
    import fromurl

    def outdated(e):
        """The editor updates yt-dlp and calls again with --last-try."""
        emit(error=str(e), outdated=True)
        sys.exit(1)
    if args.resolve:
        songs = []
        for u in args.resolve.replace(";", " ").split():
            try:
                songs += fromurl.resolve(u, args.last_try)
            except Exception as e:  # noqa: BLE001
                if not args.last_try and fromurl.looks_outdated(e):
                    outdated(e)
                emit(stage="warn", pct=0, msg=f"{u}: {type(e).__name__}: {e}")
        emit(done=True, songs=fromurl.mark_duets(songs))
        return
    if args.lyrics:
        song = read_json(Path(args.lyrics))
        emit(done=True, **fromurl.find_lyrics(song, Path(args.out) / "song.ogg" if args.out else None, manual=True))
        return
    song = read_json(Path(args.song))
    try:
        got = fromurl.fetch(song, Path(args.out), progress, args.last_try)
    except Exception as e:  # noqa: BLE001
        if not args.last_try and fromurl.looks_outdated(e):
            outdated(e)
        raise
    emit(done=True, **got)


# ── learn (from the user's corrections of the generated vocals) ──

def cmd_learn(args):
    import vocal_learn
    roots = [Path(r) for r in (args.roots or "").split(";") if r.strip()] or vocal_learn.default_roots()
    if args.reset:
        emit(done=True, reset=vocal_learn.reset())
        return
    if args.status:
        emit(done=True, **vocal_learn.status(roots))
        return
    res = vocal_learn.learn(roots, pick_device(args.device), progress)
    emit(done=True, **res)


# ── convert (opus → ogg vorbis, for Clone Hero and the editor's own player) ──

def cmd_convert(args):
    """
    .opus (or anything libsndfile reads) → .ogg Vorbis. Opus goes through libopusfile (PyOgg):
    libsndfile's own Opus reader stops mid-file on some encoders ("file is malformed").
    """
    import numpy as np
    import soundfile as sf
    src, out = Path(args.inp), Path(args.out)
    if not src.exists():
        fail(f"No existe: {src}")
    progress("convert", 0, f"Convirtiendo {src.name}…")
    if src.suffix.lower() == ".opus":
        import ctypes
        import pyogg
        f = pyogg.OpusFile(str(src))
        n = f.buffer_length // 2
        pcm = np.ctypeslib.as_array(ctypes.cast(f.buffer, ctypes.POINTER(ctypes.c_int16)), shape=(n,)).reshape(-1, f.channels)
        y = pcm.astype(np.float32) / 32768.0
        sr = int(f.frequency)
    else:
        y, sr = sf.read(str(src), dtype="float32", always_2d=True)
    tmp = out.with_suffix(out.suffix + ".tmp")
    total = len(y)
    block = sr * 10
    with sf.SoundFile(str(tmp), "w", samplerate=sr, channels=y.shape[1], format="OGG", subtype="VORBIS") as fout:
        for a in range(0, total, block):
            fout.write(np.ascontiguousarray(y[a:a + block]))
            progress("convert", min(99.0, 100.0 * (a + block) / max(1, total)), f"Convirtiendo {src.name}… {min(total, a + block) / sr:.0f} s")
    os.replace(tmp, out)
    progress("convert", 100, f"{out.name} listo")
    emit(done=True, out=str(out), seconds_audio=round(total / sr, 1), samplerate=sr, channels=int(y.shape[1]))


# ── tempo (a new chart from an audio file: BPM and first beat) ───────────

def beat_this_beats(src: Path, device: str):
    """Beat This! (Foscarin, Schlüter & Widmer, ISMIR 2024; MIT, code in beat_this/): beats and
    downbeats in seconds. The checkpoint (≈ 80 MB) is fetched once into TORCH_HOME."""
    import numpy as np
    from beat_this.inference import Audio2Beats
    y, sr = load_audio(src, 22050, mono=True)
    import torch
    from beat_this.inference import CHECKPOINT_URL
    ckpt = Path(torch.hub.get_dir()) / "checkpoints" / "beat_this-final0.ckpt"
    if not ckpt.exists():
        verify.fetch(f"{CHECKPOINT_URL}/final0.ckpt", ckpt, verify.SHA256[ckpt.name])
    model = Audio2Beats(checkpoint_path=str(ckpt), device=device, dbn=False)
    beats, downbeats = model(np.asarray(y, dtype=np.float64), sr)
    return np.asarray(beats, dtype=float), np.asarray(downbeats, dtype=float)


def cmd_tempo(args):
    """
    Beat tracking on the audio: the BPM (from the median beat interval, more stable than the raw
    tempo estimate) and where the first beat — and the first bar — falls, for the tempo map of an
    empty chart. Beat This! when it can run (it also finds the downbeats); librosa otherwise.
    """
    import numpy as np
    import librosa
    src = Path(args.inp)
    if not src.exists():
        fail(f"No existe: {src}")
    progress("tempo", 0, f"Escuchando el pulso de {src.name}…")
    y, sr = load_audio(src, 22050, mono=True)
    if len(y) < sr:
        fail("Audio demasiado corto")
    engine, downbeats = "librosa", None
    if getattr(args, "engine", "auto") in ("auto", "beat_this"):
        try:
            beats, downbeats = beat_this_beats(src, pick_device(getattr(args, "device", "auto")))
            engine = "beat_this"
        except Exception as e:  # noqa: BLE001
            if args.engine == "beat_this":
                fail(f"Beat This! no pudo leer el pulso: {e}")
            emit(stage="warn", pct=0, msg=f"Beat This! no disponible ({e}); se usa librosa")
    if engine == "librosa":
        onset = librosa.onset.onset_strength(y=y, sr=sr)
        tempo, beats = librosa.beat.beat_track(onset_envelope=onset, sr=sr, units="time", trim=False)
        tempo = float(np.atleast_1d(tempo)[0])
    else:
        tempo = 60.0 / float(np.median(np.diff(beats))) if len(beats) > 1 else 120.0
    if len(beats) >= 8:
        d = np.diff(beats)
        d = d[(d > 0.2) & (d < 2.0)]
        if len(d):
            tempo = 60.0 / float(np.median(d))
    # the first beat: first onset-energy peak near the first tracked beat
    first = float(beats[0]) if len(beats) else 0.0
    if downbeats is not None and len(downbeats) and len(beats) > 4:
        # an empty chart puts the first audio beat on beat 2 of bar 1 (a beat of lead-in before it),
        # so the bar lines fall on the downbeats when that beat is the one 3 beats before a downbeat
        bl = list(beats)
        for d in downbeats:
            k = int(np.argmin(np.abs(np.asarray(bl) - d)))
            if k >= 3 and bl[k - 3] >= 0.04:
                first = float(bl[k - 3])
                break
    # a song is not played at 370 BPM: an octave error of the tracker is folded into the usual range
    while tempo > 200:
        tempo /= 2
    while tempo < 55:
        tempo *= 2
    # beat trackers confuse a tempo with its 2:3 / 3:4 / 2:1 relatives: hand the user the alternatives too
    alts = sorted(set(round(tempo * r, 1) for r in (0.5, 2 / 3, 0.75, 4 / 3, 1.5, 2.0) if 50 <= tempo * r <= 240))
    out = {"bpm": round(tempo, 3), "first_beat_ms": round(first * 1000, 1), "beats": len(beats), "alternatives": alts,
           "engine": engine}
    if downbeats is not None and len(downbeats):
        out["first_downbeat_ms"] = round(float(downbeats[0]) * 1000, 1)
        out["beat_times"] = [round(float(b), 4) for b in beats]
        out["downbeat_times"] = [round(float(b), 4) for b in downbeats]
    if args.out:
        write_json(Path(args.out), out)
    progress("tempo", 100, f"{out['bpm']:.1f} BPM, primer tiempo a {first:.2f} s")
    emit(done=True, **out)


def cmd_sync(args):
    """Where written notes (a karaoke's) fall against the voice of this audio (vocal_sync.py)."""
    import vocal_sync
    audio, work = Path(args.inp), Path(args.workdir)
    if not audio.exists():
        fail(f"No existe el audio: {audio}")
    notes = json.loads(Path(args.notes).read_text(encoding="utf-8-sig"))
    work.mkdir(parents=True, exist_ok=True)
    device = pick_device(args.device)
    vocals = audio
    if not args.is_vocals:
        vocals = work / "vocals.wav"
        cmd_separate(argparse.Namespace(inp=str(audio), out=str(vocals), model=args.sep_model, device=device))
    progress("sync", 50, "Comparando las notas con la voz…")
    out = vocal_sync.run(vocals, notes, device)
    progress("sync", 100, "Notas comparadas con la voz")
    emit(done=True, **out)


# ── main ─────────────────────────────────────────────────────────────────

def main(argv=None):
    ap = argparse.ArgumentParser(prog="vocalai")
    sub = ap.add_subparsers(dest="cmd", required=True)

    sub.add_parser("check")

    p = sub.add_parser("models", help="what the generators download on first use (installer.py)")
    p.add_argument("--check", action="store_true")
    p.add_argument("--install", default="", help="the id of one component")

    p = sub.add_parser("separate")
    p.add_argument("--in", dest="inp", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--model", default="htdemucs_ft")
    p.add_argument("--device", default="auto")

    p = sub.add_parser("pitch")
    p.add_argument("--in", dest="inp", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--model", default="full")
    p.add_argument("--device", default="auto")

    p = sub.add_parser("align")
    p.add_argument("--in", dest="inp", required=True)
    p.add_argument("--lyrics", required=True)
    p.add_argument("--lang", default="en")
    p.add_argument("--out", required=True)
    p.add_argument("--model", default=None)
    p.add_argument("--device", default="auto")

    p = sub.add_parser("notes")
    p.add_argument("--f0", required=True)
    p.add_argument("--align", required=True)
    p.add_argument("--out", required=True)

    p = sub.add_parser("convert", help="audio → .ogg (Vorbis); reads anything libsndfile does, e.g. .opus")
    p.add_argument("--in", dest="inp", required=True)
    p.add_argument("--out", required=True)

    p = sub.add_parser("karaoke")
    p.add_argument("--in", dest="inp", required=True)
    p.add_argument("--lead", required=True)
    p.add_argument("--backing", required=True)
    p.add_argument("--model", default=KARAOKE_MODEL)
    p.add_argument("--device", default="auto")

    p = sub.add_parser("tempo")
    p.add_argument("--in", dest="inp", required=True)
    p.add_argument("--out", default=None)
    p.add_argument("--engine", default="auto", choices=["auto", "beat_this", "librosa"])
    p.add_argument("--device", default="auto")

    p = sub.add_parser("sync", help="how far written notes are from the voice of an audio")
    p.add_argument("--in", dest="inp", required=True)
    p.add_argument("--notes", required=True, help="json [[start ms, end ms, midi], …]")
    p.add_argument("--workdir", required=True)
    p.add_argument("--is-vocals", action="store_true", help="the audio is already the voice alone")
    p.add_argument("--sep-model", default="htdemucs_ft")
    p.add_argument("--device", default="auto")

    p = sub.add_parser("url", help="songs from YouTube / YouTube Music / Spotify links")
    p.add_argument("--check", action="store_true", help="are yt-dlp and ffmpeg installed")
    p.add_argument("--resolve", default="", help="links (one per line): the songs they hold")
    p.add_argument("--song", default="", help="a song (json from --resolve) to download with its lyrics and cover")
    p.add_argument("--lyrics", default="", help="a song (json) whose lyrics the user is looking for; --out: where its audio is, if downloaded")
    p.add_argument("--out", default="")
    p.add_argument("--last-try", action="store_true", help="do not ask for a newer yt-dlp: do what can be done with this one")
    p = sub.add_parser("learn", help="learn from the user's corrections of the generated vocals")
    p.add_argument("--roots", default="", help="the editor's song data folders, separated by ;")
    p.add_argument("--status", action="store_true")
    p.add_argument("--reset", action="store_true")
    p.add_argument("--device", default="auto")
    p = sub.add_parser("run")
    p.add_argument("--audio", required=True)
    p.add_argument("--is-vocals", action="store_true", help="the audio is already the vocal stem")
    p.add_argument("--lyrics", required=True)
    p.add_argument("--lang", default="en")
    p.add_argument("--workdir", required=True)
    p.add_argument("--out", default=None)
    p.add_argument("--device", default="auto")
    p.add_argument("--sep-model", default="htdemucs_ft")
    p.add_argument("--pitch-model", default="full", help="full / tiny (torchcrepe) or rmvpe")
    p.add_argument("--notes-model", default="auto", choices=["auto", "some", "charter", "crepe"],
                   help="some: SOME decides each syllable's pitch and the melismas; charter: the own model "
                        "trained on the library's PART VOCALS; auto: charter when installed, else SOME; "
                        "crepe: the median of the pitch curve")
    p.add_argument("--harmony-model", default="auto", choices=["auto", "poly"],
                   help="auto: the own harmony model (trained on the library's HARM2 / HARM3) when installed; "
                        "poly: the polyphonic analysis of the backing (Basic Pitch)")
    p.add_argument("--align-model", default=None)
    p.add_argument("--align-json", default=None, help="use these word/syllable times instead of aligning")
    p.add_argument("--hints", default=None, help="a text file of // hint lines (hints.py), read after the lyrics")
    p.add_argument("--harmony", action="store_true", help="same as --voices 2")
    p.add_argument("--voices", type=int, default=1, help="1 = lead only, 2 = + one harmony, 3 = + two harmonies")
    p.add_argument("--arrangement", default="auto", choices=["auto", "solo", "coros", "duet-alt", "duet-harm", "trio"],
                   help="what the voices are: auto | solo | coros (1 singer + backing) | duet-alt (two singers taking turns) | duet-harm (two at once) | trio")
    p.add_argument("--singers", default="auto", choices=["auto", "force", "off", "voice"],
                   help="duet detection: auto | force two singers | off | voice (with duet-alt: ( ) are coros, not the second singer)")
    p.add_argument("--harmony-mode", default="poly", choices=["poly", "legacy"],
                   help="poly = Basic Pitch on the backing stem (V2 = upper voice, V3 = lower); legacy = CREPE + second karaoke pass")
    p.add_argument("--karaoke-model", default=KARAOKE_MODEL)

    args = ap.parse_args(argv)
    try:
        {"check": cmd_check, "separate": cmd_separate, "pitch": cmd_pitch, "align": cmd_align,
         "notes": cmd_notes, "karaoke": cmd_karaoke, "convert": cmd_convert, "tempo": cmd_tempo, "run": cmd_run,
         "learn": cmd_learn, "url": cmd_url, "sync": cmd_sync, "models": cmd_models}[args.cmd](args)
    except SystemExit:
        raise
    except KeyboardInterrupt:
        fail("Cancelado", 2)
    except Exception as e:  # noqa: BLE001
        import traceback
        traceback.print_exc(file=sys.stderr)
        fail(f"{type(e).__name__}: {e}")


if __name__ == "__main__":
    main()
