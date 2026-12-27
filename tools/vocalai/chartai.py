"""
chartai — experimental drums / bass / guitar / keys chart generation for MidiLyricEditor.

Wraps the STRUM pipeline (https://github.com/opria123/strum, MIT: two-stage CRNN drum
transcription + neural onset / Basic Pitch string transcription) the way OCTAVE does: the STRUM
source is downloaded from GitHub and its checkpoints from the Hugging Face hub into
%LOCALAPPDATA%\\MidiLyricEditor\\ai\\strum, then driven from here. Drums come out of STRUM's
own pipeline; for bass, guitar and keys STRUM supplies the onsets, pitches and (guitar) frets and
the chart itself — lanes, sustains, the four difficulties — is built here.

Sub-commands
  check    --strum-dir D                       → {"ready", "missing", "bytes_missing"}
  install  --strum-dir D                       download source + checkpoints (progress on stdout)
  run      --strum-dir D --workdir W --out J --tempo T.json [--drums] [--bass] [--guitar] [--keys]
           [--drums-audio F ...] [--bass-audio F] [--guitar-audio F] [--keys-audio F] [--mix F ...]

Protocol: one JSON object per line on stdout ({"stage","pct","msg"} / {"done":true,...} /
{"error"}), like vocalai.py. Times in the result JSON are milliseconds of the audio; the app
converts them to ticks with the song's real tempo map.
"""
from __future__ import annotations

import random
import argparse
import bisect
import collections
import json
import logging
import math
import os
import shutil
import sys
import tempfile
import time
import urllib.request
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from vocalai import emit, progress, fail, file_sig, read_json, write_json, pick_device, load_audio  # noqa: E402
import riffs  # noqa: E402
import structure  # noqa: E402
import verify  # noqa: E402

VERSION = 4

# Pinned STRUM revision (master on 2026-05-10) and the checkpoints the drums / bass paths load.
STRUM_SHA = "9f420cb6550284d15188e9b69f27614ee62fa731"
STRUM_ZIP = f"https://codeload.github.com/opria123/strum/zip/{STRUM_SHA}"
HF_REPO = "opria123/strum"
HF_REV = "6f8997f53c6eb04e0cb38f679c593d27ae89ab7f"      # the hashes below are this revision's
HF_FILE = "https://huggingface.co/" + HF_REPO + f"/resolve/{HF_REV}/{{path}}"
# hub path → (path under <src>/checkpoints (STRUM loads them relative to its source root), SHA-256)
CHECKPOINTS = {
    "drums/drums_v14/best.pt": ("drums_v14/best.pt",
        "91b1b35c006b961b829e0727fbdbc3bae09955c3d0821f57717b91472def2850"),
    "drums/drums_mc_onset/best.pt": ("drums_mc_onset/best.pt",
        "bcaba509503aba23095465787c6526bb54a7f83567664298b698a76b78898b0a"),
    "drums/drums_phase3/best.pt": ("drums_phase3/best.pt",
        "10c93950929baaf944a0c3ce7162ee6e527d8378ada3806f78c4c3af956c9362"),
    "drums/tom_refinement_demucs/best.pt": ("tom_refinement_demucs/best.pt",
        "1fe155b2989ec3bfd62ff55e31aa700288a965f1ada00e9c47e68883cadbc8d4"),
    "drums_classifier_ensemble/onset_classifier/best_f1.pt": ("onset_classifier/best_f1.pt",
        "df4791c60d24e549516d8f2634420de6cf4f310216a56026c285c2129f9a7a1a"),
    "drums_classifier_ensemble/onset_classifier_v4/best_f1.pt": ("onset_classifier_v4/best_f1.pt",
        "b499bd222d8ad84dbbe533e015762fb0efe59553eba0ee1c00fe4298da770bee"),
    "drums_classifier_ensemble/onset_classifier_v6/best_f1.pt": ("onset_classifier_v6/best_f1.pt",
        "68059062799133d1cd243b7dfc23455b706490e14c44cf10b081594eadab638b"),
    "drums_classifier_ensemble/onset_classifier_v12_clean/best_f1.pt": ("onset_classifier_v12_clean/best_f1.pt",
        "fc2c8b2541aa22fd9490c3882fb744ef66849f2f43780e05693c625cc68b53bc"),
    "drums_classifier_ensemble/onset_classifier_v15/best_f1.pt": ("onset_classifier_v15/best_f1.pt",
        "878e0a0f314cb429b51dc04db6ea271fda735e4cc5af95821d2bca06e593c7a7"),
    "drums_classifier_ensemble/onset_classifier_v16/best_f1.pt": ("onset_classifier_v16/best_f1.pt",
        "0aace0da9228ba3da8cb8c9904add3ae40167887675c2aab8351dd2d24e11252"),
    "drums_classifier_ensemble/onset_classifier_v17/best_f1.pt": ("onset_classifier_v17/best_f1.pt",
        "4d81f533b298b1eed731bc6072ef7d3b253263e00cba41d113ddb48cee196422"),
    "guitar/guitar_v2_onset/best.pt": ("guitar_v2/guitar_v2_onset/best.pt",
        "d3fff1c2ce0e2c4a0154a215c59e65690b7e73f78f95386276369f5a4283cb54"),
    "guitar/fret_mapper_v4.pt": ("fret_mapper_v4.pt",
        "c7286222659bb40ba7d6ef2012e30155afe5d32cdc702f4ba9b4699ae0cc0411"),
    "section_classifier/best.pt": ("section_classifier/best.pt",
        "274a23e8c4ba716e4be70cb6f747cc06fad60aff246c1af7aa6871633dcb91ce"),
}
# approximate sizes (MB) for the progress bar / the "download ≈ N GB" hint
CHECKPOINT_MB = {
    "drums/drums_v14/best.pt": 509, "drums/drums_mc_onset/best.pt": 169, "drums/drums_phase3/best.pt": 501,
    "drums/tom_refinement_demucs/best.pt": 3,
    "drums_classifier_ensemble/onset_classifier/best_f1.pt": 39,
    "drums_classifier_ensemble/onset_classifier_v4/best_f1.pt": 39,
    "drums_classifier_ensemble/onset_classifier_v6/best_f1.pt": 39,
    "drums_classifier_ensemble/onset_classifier_v12_clean/best_f1.pt": 56,
    "drums_classifier_ensemble/onset_classifier_v15/best_f1.pt": 56,
    "drums_classifier_ensemble/onset_classifier_v16/best_f1.pt": 58,
    "drums_classifier_ensemble/onset_classifier_v17/best_f1.pt": 56,
    "guitar/guitar_v2_onset/best.pt": 24, "guitar/fret_mapper_v4.pt": 2, "section_classifier/best.pt": 1,
}
SOURCE_MARKER = ".mle-source-version"
DEMUCS_MODEL = "htdemucs_ft"      # drums + bass (the model STRUM's drum stage was tuned on)
DEMUCS_6S = "htdemucs_6s"         # the only Demucs with guitar and piano stems
STEM_MODEL = {"drums": DEMUCS_MODEL, "bass": DEMUCS_MODEL, "guitar": DEMUCS_6S, "keys": DEMUCS_6S, "other": DEMUCS_6S}
STEM_GROUP = {DEMUCS_MODEL: ("drums", "bass"), DEMUCS_6S: ("guitar", "keys", "other")}
SOURCE_NAME = {"drums": "drums", "bass": "bass", "guitar": "guitar", "keys": "piano", "other": "other"}
# guitar / keys / other: htdemucs_6s, or BS-RoFormer SW (jarredou, 6 stems) through audio-separator
STEM6_ENGINE = os.environ.get("MLE_STEM6", "demucs")
ROFORMER_6S = "BS-Roformer-SW.ckpt"
KIND_ES = {"drums": "batería", "bass": "bajo", "guitar": "guitarra", "keys": "teclado", "other": "otros instrumentos"}


# ── install / check ──────────────────────────────────────────────────────

def src_dir(strum_dir: Path) -> Path:
    return strum_dir / "src"


def source_ok(strum_dir: Path) -> bool:
    d = src_dir(strum_dir)
    marker = d / SOURCE_MARKER
    return (d / "scripts" / "batch_pipeline.py").exists() and marker.exists() and marker.read_text().strip() == STRUM_SHA


def missing_checkpoints(strum_dir: Path) -> list[str]:
    root = src_dir(strum_dir) / "checkpoints"
    return [hub for hub, (flat, _) in CHECKPOINTS.items() if not (root / flat).exists()]


def cmd_check(args):
    strum = Path(args.strum_dir)
    missing = missing_checkpoints(strum)
    ok = source_ok(strum) and not missing
    emit(done=True, ready=ok, source=source_ok(strum), missing=len(missing),
         bytes_missing=sum(CHECKPOINT_MB.get(m, 50) for m in missing) * 1_000_000,
         strum_sha=STRUM_SHA)


def _download(url: str, dest: Path, label: str, pct_from: float, pct_to: float, stage: str, sha256: str = ""):
    dest.parent.mkdir(parents=True, exist_ok=True)
    tmp = dest.with_suffix(dest.suffix + ".part")
    req = urllib.request.Request(url, headers={"User-Agent": "MidiLyricEditor/chartai"})
    with urllib.request.urlopen(req, timeout=60) as resp, open(tmp, "wb") as f:
        total = int(resp.headers.get("Content-Length") or 0)
        got = 0
        last = 0.0
        while True:
            buf = resp.read(1 << 20)
            if not buf:
                break
            f.write(buf)
            got += len(buf)
            now = time.time()
            if now - last > 0.5:
                last = now
                frac = got / total if total else 0.0
                progress(stage, pct_from + (pct_to - pct_from) * frac,
                         f"{label}: {got / 1e6:.0f}{' / ' + format(total / 1e6, '.0f') if total else ''} MB")
    if sha256:
        verify.check(tmp, sha256)
    os.replace(tmp, dest)


def cmd_install(args):
    strum = Path(args.strum_dir)
    strum.mkdir(parents=True, exist_ok=True)
    d = src_dir(strum)
    if not source_ok(strum):
        progress("install", 0, "Descargando el código de STRUM (GitHub)…")
        with tempfile.TemporaryDirectory(prefix="mle-strum-") as tdir:
            zip_path = Path(tdir) / "strum.zip"
            _download(STRUM_ZIP, zip_path, "Código de STRUM", 0, 4, "install")
            with zipfile.ZipFile(zip_path) as z:
                z.extractall(tdir)
            roots = [p for p in Path(tdir).iterdir() if p.is_dir() and p.name.startswith("strum-")]
            if not roots:
                fail("El zip de STRUM no tiene la carpeta esperada")
            keep_ckpt = d / "checkpoints"
            saved = None
            if keep_ckpt.exists():
                saved = strum / "checkpoints.keep"
                if saved.exists():
                    shutil.rmtree(saved)
                shutil.move(str(keep_ckpt), str(saved))
            if d.exists():
                shutil.rmtree(d)
            shutil.move(str(roots[0]), str(d))
            if saved is not None:
                shutil.move(str(saved), str(keep_ckpt))
        (d / SOURCE_MARKER).write_text(STRUM_SHA)
        progress("install", 5, "Código de STRUM listo")
    missing = missing_checkpoints(strum)
    total_mb = sum(CHECKPOINT_MB.get(m, 50) for m in missing) or 1
    done_mb = 0
    for hub in missing:
        name, sha256 = CHECKPOINTS[hub]
        flat = d / "checkpoints" / name
        mb = CHECKPOINT_MB.get(hub, 50)
        a = 5 + 95 * done_mb / total_mb
        b = 5 + 95 * (done_mb + mb) / total_mb
        _download(HF_FILE.format(path=hub), flat, Path(hub).parent.name or hub, a, b, "install", sha256)
        done_mb += mb
    progress("install", 100, "Modelos de STRUM listos")
    emit(done=True, ready=True)


# ── STRUM bridge ─────────────────────────────────────────────────────────

class _LogBridge(logging.Handler):
    """Forwards STRUM's log lines as progress messages (the pct creeps up between milestones)."""

    def __init__(self):
        super().__init__(level=logging.INFO)
        self.stage = "drums"
        self.pct = 0.0
        self.pct_max = 100.0

    def set(self, stage: str, pct: float, pct_max: float):
        self.stage, self.pct, self.pct_max = stage, pct, pct_max

    def emit(self, record):
        try:
            msg = record.getMessage().strip()
        except Exception:  # noqa: BLE001
            return
        if not msg or record.levelno < logging.INFO:
            return
        self.pct = min(self.pct_max, self.pct + (self.pct_max - self.pct) * 0.08)
        progress(self.stage, self.pct, msg[:160])


def load_strum(strum_dir: Path):
    d = src_dir(strum_dir)
    if not source_ok(strum_dir):
        fail("STRUM no está instalado: descarga los modelos primero")
    for p in (str(d), str(d / "scripts")):
        if p not in sys.path:
            sys.path.insert(0, p)
    os.chdir(d)   # STRUM loads checkpoints/... relative to its root
    os.environ.setdefault("STRUM_USE_DRUMSEP", "0")      # optional MSST drum-kit separation: not installed
    os.environ.setdefault("WANDB_MODE", "offline")
    import importlib
    bp = importlib.import_module("batch_pipeline")
    return bp


def _mix_to_wav(paths: list[Path], out: Path, sr: int = 44100) -> Path:
    """Sums the given audio files (stems) into one stereo wav."""
    import numpy as np
    import soundfile as sf
    total = None
    for p in paths:
        y, _ = load_audio(p, sr, mono=False)
        if y.shape[0] == 1:
            y = np.repeat(y, 2, axis=0)
        y = y[:2]
        if total is None:
            total = y.copy()
        else:
            n = max(total.shape[1], y.shape[1])
            if total.shape[1] < n:
                total = np.pad(total, ((0, 0), (0, n - total.shape[1])))
            if y.shape[1] < n:
                y = np.pad(y, ((0, 0), (0, n - y.shape[1])))
            total += y
    if total is None:
        fail("Sin audio para las pistas")
    peak = float(np.abs(total).max()) or 1.0
    if peak > 0.99:
        total = total / peak * 0.99
    out.parent.mkdir(parents=True, exist_ok=True)
    sf.write(str(out), total.T, sr, subtype="PCM_16")
    return out


def _stems_sig(paths: list[Path]) -> str:
    return "|".join(file_sig(p) for p in paths)


def ensure_stem(kind: str, given: list[Path], mix: list[Path], work: Path, device: str) -> Path:
    """
    The audio to transcribe for one instrument: the song's own stem files when it has them (mixed
    to one wav), otherwise the Demucs stem of the full mix (cached in the work dir). Drums and bass
    come out of one htdemucs_ft pass, guitar and keys out of one htdemucs_6s pass.
    """
    out = work / f"strum_{kind}.wav"
    manifest = out.with_suffix(".json")
    stage = "stems" if STEM_MODEL[kind] == DEMUCS_MODEL else "stems6"   # two progress bars: one per Demucs pass
    if given:
        sig = "given|" + _stems_sig(given)
        if out.exists() and manifest.exists() and read_json(manifest).get("sig") == sig:
            return out
        progress(stage, 0, f"Preparando la pista de {KIND_ES[kind]}…")
        _mix_to_wav(given, out)
        write_json(manifest, {"sig": sig, "source": "song"})
        return out
    if not mix:
        fail(f"No hay audio para separar la pista de {KIND_ES[kind]}")
    model_name = STEM_MODEL[kind]
    engine = STEM6_ENGINE if model_name == DEMUCS_6S else "demucs"
    sig = (f"demucs|{model_name}|" if engine == "demucs" else f"{engine}|{ROFORMER_6S}|") + _stems_sig(mix)
    if out.exists() and manifest.exists() and read_json(manifest).get("sig") == sig:
        progress(stage, 100, f"Pista de {KIND_ES[kind]} ya separada (caché)")
        return out
    mix_wav = work / "strum_mix.wav"
    if len(mix) == 1 and mix[0].suffix.lower() == ".wav":
        mix_wav = mix[0]
    elif not (mix_wav.exists() and (work / "strum_mix.json").exists() and read_json(work / "strum_mix.json").get("sig") == _stems_sig(mix)):
        progress(stage, 0, "Mezclando las pistas de la canción…")
        _mix_to_wav(mix, mix_wav)
        write_json(work / "strum_mix.json", {"sig": _stems_sig(mix)})
    group = STEM_GROUP[model_name]
    outs = {SOURCE_NAME[k]: work / f"strum_{k}.wav" for k in group}
    if engine == "roformer":
        separate_roformer(mix_wav, outs, device, " y ".join(KIND_ES[k] for k in group), stage)
    else:
        separate_stems(mix_wav, outs, device, model_name, " y ".join(KIND_ES[k] for k in group), stage)
    for k in group:
        write_json(work / f"strum_{k}.json", {"sig": sig, "source": engine})
    return out


def separate_roformer(src: Path, outs: dict[str, Path], device: str, label: str, stage: str):
    """BS-RoFormer SW (six stems) through audio-separator; writes the requested sources. The model file
    is downloaded once into the AI folder's «uvr» folder (MLE_UVR_DIR overrides it)."""
    import logging
    import shutil as _sh
    import threading
    from audio_separator.separator import Separator
    model_dir = Path(os.environ.get("MLE_UVR_DIR") or (Path(os.environ.get("MLE_AI_DIR") or Path(os.environ.get("LOCALAPPDATA", ".")) / "MidiLyricEditor" / "ai") / "uvr"))
    model_dir.mkdir(parents=True, exist_ok=True)
    tmp = outs[next(iter(outs))].parent / "roformer_out"
    tmp.mkdir(parents=True, exist_ok=True)
    progress(stage, 2, "Cargando BS-RoFormer (6 pistas)…")
    sep = Separator(log_level=logging.ERROR, model_file_dir=str(model_dir), output_dir=str(tmp),
                    output_format="WAV", use_soundfile=True)
    verify.separator_model(sep, ROFORMER_6S)
    result = {}

    def job():
        try:
            result["files"] = sep.separate(str(src))
        except Exception as e:  # noqa: BLE001
            result["error"] = e

    th = threading.Thread(target=job, daemon=True)
    t0 = time.time()
    th.start()
    while th.is_alive():
        th.join(2.0)
        progress(stage, min(92.0, 5 + 2 * (time.time() - t0)), f"Separando {label} con BS-RoFormer… ({int(time.time() - t0)} s)")
    if "error" in result:
        raise result["error"]
    files = [Path(f) if Path(f).is_absolute() else tmp / f for f in result.get("files") or []]
    for source, dest in outs.items():
        hit = [f for f in files if f"({source})" in f.name.lower() or f"_{source}" in f.name.lower()]
        if not hit:
            raise RuntimeError(f"BS-RoFormer no dejó la pista «{source}»: {[f.name for f in files]}")
        _sh.move(str(hit[0]), str(dest))
    _sh.rmtree(tmp, ignore_errors=True)
    progress(stage, 100, f"{label[:1].upper()}{label[1:]}: pistas separadas (BS-RoFormer)")
    del sep
    import torch
    if device.startswith("cuda"):
        torch.cuda.empty_cache()


def separate_stems(src: Path, outs: dict[str, Path], device: str, model_name: str = DEMUCS_MODEL, label: str = "batería y bajo",
                   stage: str = "stems"):
    """Demucs on the full mix; writes the requested sources (60 s chunks, crossfade)."""
    import numpy as np
    import torch
    import soundfile as sf
    from demucs.pretrained import get_model
    from demucs.apply import apply_model
    progress(stage, 2, f"Cargando Demucs ({model_name})…")
    verify.demucs_weights(model_name)
    model = get_model(model_name)
    model.to(device)
    model.eval()
    sr = model.samplerate
    y, _ = load_audio(src, sr, mono=False)
    if y.shape[0] == 1:
        y = np.repeat(y, 2, axis=0)
    y = y[:2]
    wav = torch.from_numpy(y)
    ref = wav.mean(0)
    mean, std = ref.mean(), ref.std() + 1e-8
    wav = (wav - mean) / std
    idx = {k: model.sources.index(k) for k in outs}
    total = wav.shape[1]
    chunk, overlap = int(sr * 60), int(sr * 4)
    bufs = {k: torch.zeros(2, total) for k in outs}
    weight = torch.zeros(total)
    pos, done = 0, 0
    n_chunks = max(1, math.ceil((total - overlap) / (chunk - overlap)))
    while pos < total:
        a, b = pos, min(total, pos + chunk)
        seg = wav[:, a:b]
        random.seed(pos)                                    # its random shift: the same song gives the same result
        with torch.inference_mode():
            out = apply_model(model, seg[None], device=device, shifts=1, split=True, overlap=0.25, progress=False)[0]
        n = b - a
        w = torch.ones(n)
        fade = min(overlap, n)
        if a > 0:
            w[:fade] = torch.linspace(0, 1, fade)
        if b < total:
            w[n - fade:] = torch.linspace(1, 0, fade)
        for k, i in idx.items():
            bufs[k][:, a:b] += out[i].cpu() * w
        weight[a:b] += w
        done += 1
        progress(stage, 5 + 90 * done / n_chunks, f"Separando {label}… {done}/{n_chunks}")
        if b >= total:
            break
        pos = b - overlap
    for k, p in outs.items():
        buf = bufs[k] / weight.clamp(min=1e-6) * std + mean
        p.parent.mkdir(parents=True, exist_ok=True)
        sf.write(str(p), buf.numpy().T, sr, subtype="PCM_16")
    progress(stage, 100, f"{label[:1].upper()}{label[1:]}: pistas separadas")
    del model
    if device.startswith("cuda"):
        torch.cuda.empty_cache()


# ── guitar / bass / keys: onsets + pitches → a chart with four difficulties ──────────────
#
# STRUM gives the onsets (CRNN) and the pitches (Basic Pitch); the rest is done here the way
# charters do it: lanes that follow the melody (the same note always on the same colour, rare
# notes merged into their neighbour, octaves folded when colours run out), sustains that hold
# while the note rings, and lower difficulties thinned on the beat grid instead of "every Nth
# note".

GRID_SNAP_MS = 35.0          # an onset this close to a 1/32 or 1/24 line is put on it
# A bass line sits on 16ths and triplet 8ths; a 50s upright bass with a band playing without a click
# wanders further from the grid than a modern stem, so the bass snaps to those lines from further away
BASS_SNAP_MS = 50.0
BASS_DIVISIONS = (4, 3)
SECTION_FORCE = 0.62         # a bar of a repeated SECTION is only levelled when it already looks
                             # this much like the other times that section comes round (a riff is
                             # played the same way, a whole verse is not, so the bar has to earn it)
LANE_MAP_CHANGE = 0.30       # a section gets its own colours when this many of its notes would move
LANE_MAP_MIN = 20            # …and only if it has that many notes to judge by
CHORD_MAX = {"guitar": 3, "bass": 1, "keys": 3}   # Expert plays the chords the guitar really strums
N_LANES = {"expert": 5, "hard": 5, "medium": 4, "easy": 3}
LATENCY_MS = "10"            # STRUM adds 25 ms to its guitar onsets; measured against real charts ≈ +17 ms late
# Basic Pitch reports note times as frame / 86, but its unwrapped output keeps 142 frames per 36164-sample
# hop (86.58 frames/s): its times run 0.67 % late (1.6 s at the end of a 4-minute song). Measured against
# CREPE on a vocal stem: 54 % agreement at 86 fps, 99 % at 86.58.
BP_TIME_SCALE = 86.0 / (22050.0 / (36164.0 / 142.0))


def bp_predict(wav: Path, **kw):
    """Basic Pitch notes with their times put back on the real clock (see BP_TIME_SCALE)."""
    from src.inference.guitar_hybrid_v2 import basic_pitch_predict
    out = []
    for n in basic_pitch_predict(Path(wav), **kw):
        n.t_start *= BP_TIME_SCALE
        n.t_end *= BP_TIME_SCALE
        out.append(n)
    return out


class Ev:
    """One onset: lanes (a chord = several), how long the sound rings (ms), the pitches heard."""
    __slots__ = ("t", "lanes", "ring", "pitches", "beat", "grid", "raw", "sus", "chord", "src", "slide")

    def __init__(self, t: float, lanes, ring: float = 0.0, pitches=()):
        self.t = float(t)
        self.lanes = sorted(set(int(l) for l in lanes))
        self.ring = float(ring)
        self.pitches = tuple(pitches)
        self.beat = 0.0
        self.grid = "other"
        self.raw = float(t)
        self.sus = 0.0         # Expert sustain length (ms), 0 = tap
        self.chord = 1         # how many distinct notes sound at the onset (guitar: chord size)
        self.src = ""          # which stem the onset came from (guitar / keys / other)
        self.slide = None      # (target_pitch, target_ms): the note slides to another pitch before the next onset

    def clone(self) -> "Ev":
        c = Ev(self.t, self.lanes, self.ring, self.pitches)
        c.beat, c.grid, c.raw, c.sus, c.chord, c.src, c.slide = self.beat, self.grid, self.raw, self.sus, self.chord, self.src, self.slide
        return c


def beat_fns(tempo_path: str | None, bpm_fallback: float):
    """(ms → beats, beats → ms) on the chart's exact tempo map (constant tempo without one)."""
    events, tpb = [], 480
    if tempo_path and Path(tempo_path).exists():
        d = read_json(Path(tempo_path))
        tpb = int(d.get("ticks_per_beat") or 480)
        events = [(float(e["ms"]), int(e["tick"]) / tpb, float(e["bpm"])) for e in d.get("events", [])]
        events.sort()
    if not events or events[0][0] > 0:
        events.insert(0, (0.0, 0.0, events[0][2] if events else bpm_fallback))
    ms0 = [e[0] for e in events]
    b0 = [e[1] for e in events]

    def beat_of(ms: float) -> float:
        i = max(0, bisect.bisect_right(ms0, ms) - 1)
        m, b, bpm = events[i]
        return b + (ms - m) * bpm / 60_000.0

    def ms_of(beat: float) -> float:
        i = max(0, bisect.bisect_right(b0, beat) - 1)
        m, b, bpm = events[i]
        return m + (beat - b) * 60_000.0 / bpm

    return beat_of, ms_of


def bpm_at(ms_of, beat: float) -> float:
    return 60_000.0 / max(1e-6, ms_of(beat + 1) - ms_of(beat))


def place_on_grid(evs: list[Ev], beat_of, ms_of, snap_ms: float = GRID_SNAP_MS, divisions=(8, 6)):
    """Snaps each onset to the nearest 1/32 or 1/24 line (or the `divisions` given) when it is within
    `snap_ms`, and classifies its position (beat / 8th / 16th / trip / other) for the difficulty thinning."""
    for e in evs:
        b = beat_of(e.raw)
        cands = [round(b * d) / d for d in divisions]
        best = min(cands, key=lambda c: abs(ms_of(c) - e.raw))
        if abs(ms_of(best) - e.raw) <= snap_ms:
            e.t, e.beat = ms_of(best), best
        else:
            e.t, e.beat = e.raw, b
        frac = e.beat - math.floor(e.beat + 1e-9)
        if abs(frac) < 1e-6 or abs(frac - 1) < 1e-6:
            e.grid = "beat"
        elif abs(frac - 0.5) < 1e-6:
            e.grid = "8th"
        elif min(abs(frac - 0.25), abs(frac - 0.75)) < 1e-6:
            e.grid = "16th"
        elif min(abs(frac - 1 / 3), abs(frac - 2 / 3)) < 1e-3:
            e.grid = "trip"
        else:
            e.grid = "other"
    evs.sort(key=lambda e: e.t)
    # two onsets on the same grid point are one event
    merged: list[Ev] = []
    for e in evs:
        if merged and e.t - merged[-1].t < 5.0:
            m = merged[-1]
            m.lanes = sorted(set(m.lanes) | set(e.lanes))
            m.ring = max(m.ring, e.ring)
            m.pitches = tuple(sorted(set(m.pitches) | set(e.pitches)))
            continue
        merged.append(e)
    return merged


# CREPE's lowest pitch bin is C1 (32.70 Hz). Asking for less (fmin=30, as this used to) masks every bin
# torchcrepe decodes with and it returns no voiced frame at all — the bass refinement silently did nothing
# and every bass note kept Basic Pitch's guess. A low B (30.9 Hz) is read an octave up, which the lane map
# folds anyway.
CREPE_FMIN = 32.71


def crepe_bass_pitch(evs: list[Ev], wav: Path, device: str, lo: int = 24, hi: int = 67):
    """A bass line is one note at a time: CREPE on the stem gives a far steadier pitch per onset than
    Basic Pitch's attack transients — the median over 30–150 ms after the onset, when the string has
    settled, is the note (kept when CREPE is confident there).

    CREPE is trained on voices and instruments above ~60 Hz; a bass lives at 41–100 Hz. So it listens to
    the stem an octave up (read at 8 kHz and handed over as 16 kHz: every frequency doubles, a 41 Hz E
    sits at 82 Hz) and the octave is taken off again. On the rock and roll bench (50s upright basses) the
    colours then follow the official walking lines 0.44 → 0.51 of the time; cumbia 0.48 → 0.50."""
    import numpy as np
    import torch
    import torchcrepe
    sr, hop_ms = 16000, 10
    y, _ = load_audio(wav, sr // 2, mono=True)
    y = np.asarray(y, dtype=np.float32).reshape(-1)
    hop = int(sr * hop_ms / 1000) // 2                 # 10 ms of real time at double speed
    audio = torch.from_numpy(y)[None]
    f0, pd = torchcrepe.predict(audio, sr, hop, fmin=CREPE_FMIN, fmax=1200.0, model="full", return_periodicity=True,
                                batch_size=512, device=device, decoder=torchcrepe.decode.viterbi)
    pd = torchcrepe.filter.median(pd, 3)
    f0 = f0[0].detach().cpu().numpy(); pd = pd[0].detach().cpu().numpy()
    midi = np.where(f0 > 0, 69 + 12 * np.log2(np.maximum(f0, 1e-6) / 440.0) - 12, np.nan)
    n = len(midi)
    thr = 0.5
    changed = 0
    for i, e in enumerate(evs):
        a = int((e.raw + 30) / hop_ms)
        nxt = evs[i + 1].raw if i + 1 < len(evs) else e.raw + 400
        b = int(min(e.raw + 150, nxt - 10) / hop_ms)
        if b <= a or a >= n:
            continue
        sel = (pd[a:b] >= thr) & ~np.isnan(midi[a:b])
        if sel.sum() < max(2, (b - a) // 3):
            continue
        p = int(round(float(np.median(midi[a:b][sel]))))
        while p < lo:
            p += 12
        while p > hi:
            p -= 12
        if e.pitches != (p,):
            changed += 1
        e.pitches = (p,)
        e.chord = 1
    if device.startswith("cuda"):
        torch.cuda.empty_cache()
    return changed


def bp_ring_and_pitch(evs: list[Ev], pn, inst: str):
    """For each onset: the Basic Pitch notes that start with it (else the ones sounding there); the
    lowest of the loud ones is the note (the root for a guitar chord), the intervals between the
    strings struck together the chord size; and how long the sound keeps ringing."""
    import numpy as np
    if not pn:
        return
    starts = np.array([p.t_start * 1000 for p in pn])
    ends = np.array([p.t_end * 1000 for p in pn])
    for e in evs:
        t = e.t
        idx = np.where(np.abs(starts - t) <= 80)[0]
        attack = [pn[i] for i in idx]                 # strings that are struck at this onset
        cand = attack or [pn[i] for i in np.where((starts <= t) & (ends > t))[0]]
        if cand:
            amax = max(p.amplitude for p in cand)
            loud = [p for p in cand if p.amplitude >= 0.5 * amax]
            lo_p, hi_p = min(loud, key=lambda p: p.midi).midi, max(loud, key=lambda p: p.midi).midi
            if inst == "guitar":
                # Strummed chord or single note? Only the strings struck at this onset count — what
                # is still ringing from the last chord is not being played now. A plucked string also
                # lights up its own harmonics (the octave and the fifth above it), so those two
                # intervals prove nothing; a third, a sixth, a seventh… can only come from another
                # string. With one of those it is a chord wherever it falls; root + fifth alone only
                # counts as a power chord when it lands on a strum, never in the middle of a run.
                strum = e.grid in ("beat", "8th", "trip")
                struck = [q for q in attack if q.amplitude >= 0.55 * amax] if attack else []
                pool = struck if len(struck) >= 2 or not strum else loud     # a re-strum keeps what rings
                root = min((q.midi for q in pool), default=lo_p)
                classes = {(q.midi - root) % 12 for q in pool}
                colour = classes - {0, 7}
                if len(colour) >= 2:                        # two notes that are not harmonics: a full chord
                    e.chord = 3
                elif colour or (len(classes) >= 2 and strum):
                    e.chord = 2
                else:
                    e.chord = 1
                # the lead line wins only when the onset is a single voice well above the rest
                e.pitches = (hi_p,) if e.chord == 1 and hi_p - lo_p >= 7 else (lo_p,)
            else:
                e.pitches = (lo_p,)
                e.chord = 1
        ring = max((float(pn[j].t_end * 1000 - t) for j in np.where((starts <= t + 80) & (ends > t + 60))[0]), default=0.0)
        e.ring = max(e.ring, ring)
    if inst == "guitar":
        chord_by_riff(evs)

    # slides: a new Basic Pitch note that begins between two onsets without an attack of its own, at
    # least two semitones away from the note being played — the player slid there
    if inst in ("bass", "guitar"):
        for i, e in enumerate(evs):
            if not e.pitches:
                continue
            nxt = evs[i + 1].t if i + 1 < len(evs) else e.t + 2000
            lo, hi = e.t + 100, nxt - 40
            if hi - lo < 120:
                continue
            idx = np.where((starts >= lo) & (starts <= hi))[0]
            # a real slide moves a few frets; an octave away is another note the attack model missed
            cands = [pn[j] for j in idx if 2 <= abs(pn[j].midi - e.pitches[0]) <= 7 and pn[j].amplitude >= 0.35]
            if not cands:
                continue
            tgt = max(cands, key=lambda p: p.amplitude)
            e.slide = (int(tgt.midi), float(tgt.t_start * 1000))


def chord_by_riff(evs: list[Ev], share: float = 0.4, least: int = 4):
    """A riff is played the same way every time it comes round. Basic Pitch hears the second string
    of a distorted power chord only now and then, so a note that is strummed as a chord in a good
    part of its onsets is charted as a chord in all of them (the lead notes in between, played once
    or twice, are left alone)."""
    groups: dict[int, list[Ev]] = {}
    for e in evs:
        if e.pitches:
            groups.setdefault(int(e.pitches[0]), []).append(e)
    for group in groups.values():
        if len(group) < least:
            continue
        chords = [e for e in group if e.chord > 1]
        if len(chords) < share * len(group):
            continue
        size = max(2, round(sum(e.chord for e in chords) / len(chords)))
        for e in group:
            if e.grid in ("beat", "8th", "trip"):        # a fast run in between is still single notes
                e.chord = max(e.chord, size)


def bar_energy(wav: Path, bars_ms: list[float], sr: int = 22050) -> list[float]:
    """RMS (dB) of a stem inside each bar [bars_ms[i], bars_ms[i+1])."""
    import numpy as np
    y, _ = load_audio(wav, sr, mono=True)
    y = np.asarray(y, dtype=np.float32).reshape(-1)
    out = []
    for i in range(len(bars_ms) - 1):
        a, b = int(bars_ms[i] / 1000 * sr), int(bars_ms[i + 1] / 1000 * sr)
        seg = y[max(0, a):max(a + 1, b)]
        out.append(float(20 * np.log10(np.sqrt(np.mean(seg ** 2)) + 1e-9)) if len(seg) else -99.0)
    return out


RIFF_WEIGHT = 1.2        # how much "this stem is playing a riff here" counts against standing out
GUITAR_EDGE = 0.25      # the guitar keeps the part unless another stem is clearly better
SUPPORT = ("bass",)     # stems that only fill: they never lead while a melodic instrument is playing
HOOK_PITCHES = 3        # a riff is a hook when its pattern uses this many different notes,
HOOK_PRESENCE = 0.75    # its passes really play the same thing (random noodling that happens to line
HOOK_BARS = 8           # up in rhythm scores ~0.6) and its repetitions cover at least this many bars
SPARSE = 2              # a bar with fewer onsets than this is "not playing much"
BUSY = 3                # …and another stem takes it over when it plays at least this many there
AUDIBLE_DB = -50.0      # a stem quieter than this in a bar is not playing, whatever the transcription heard
AUDIBLE_GAP = 30.0      # …nor one this far under the loudest stem of the bar
HOOK_DB = 6.0           # another stem's hook takes a bar from the lead unless it stands out this much less


def hooks(groups) -> list:
    """The repeated patterns that are a hook: several different notes, played the same way every
    time, coming back often (a bass pumping one note is not a hook, nor noodling that only lines up
    in rhythm now and then)."""
    import statistics
    return [g for g in groups
            if len({v[0] for v in g.template.values()}) >= HOOK_PITCHES and g.bars >= HOOK_BARS
            and g.presence and statistics.mean(g.presence.values()) >= HOOK_PRESENCE]


def _lead_scores(evs: list[Ev], level, usual: float, groups, bars: list[float], a: int, b: int) -> float:
    """How much a stem deserves to lead bars [a, b): hook first, then how much it stands out (louder
    than its own usual: stems are not comparable by absolute level, a bass stem is always the
    loudest) and how busy it is."""
    import numpy as np
    db = float(np.mean(level[a:b])) if b > a and len(level) >= b else -99.0
    if db <= AUDIBLE_DB + 5:
        return -99.0
    here = [e for e in evs if bars[a] <= e.raw < bars[min(b, len(bars) - 1)]]
    dens = min(1.0, len(here) / max(1.0, 4.0 * (b - a)))
    return (db - usual) / 6.0 + RIFF_WEIGHT * riffs.coverage(groups, a, b) + 0.3 * dens


def arcade_by_section(guitar: list[Ev], fills: dict[str, tuple[list[Ev], Path]], guitar_wav: Path,
                      bars: list[float], beat_of, sections) -> list[Ev]:
    """
    Who plays the arcade guitar, bar by bar. Each section has a lead, chosen by the hook first (a
    repeated pattern of at least three notes: the riff, whoever plays it), then the guitar, then
    whoever is loud and busy. Inside the section the turn passes
      • to another instrument's hook when the lead is not playing one in that bar (a keys riff
        answering the guitar), as long as it is about as loud as the lead;
      • to whoever is playing when the lead goes quiet or nearly so (fewer than two onsets in the
        bar): the hook first, the guitar second, then the busiest — so the player is never left with
        bars of nothing while the band plays on.
    A one-bar change that is not a hook is smoothed away (no flickering), and the notes another
    instrument lends are moved by octaves to the guitar's register so they spread over the colours.
    """
    import numpy as np
    cand = {"guitar": (guitar, bar_energy(guitar_wav, bars))}
    for k, (fevs, wav) in fills.items():
        cand[k] = (fevs, bar_energy(wav, bars))
    n = len(bars) - 1
    groups = {k: riffs.find(v[0], bars, beat_of) for k, v in cand.items()}
    hook = {k: hooks(g) for k, g in groups.items()}
    hook_bar = {k: {i for g in hook[k] for st in g.starts for i in range(st, st + g.width)} for k in cand}
    per_bar: dict[str, list[list[Ev]]] = {k: [[] for _ in range(n)] for k in cand}
    for k, (evs, _lvl) in cand.items():
        for e in evs:
            i = bisect.bisect_right(bars, e.raw) - 1
            if 0 <= i < n:
                per_bar[k][i].append(e)
    level = {k: v[1] for k, v in cand.items()}
    loudest = [max((level[k][i] if i < len(level[k]) else -99.0) for k in cand) for i in range(n)]
    usual = {}
    for k in cand:
        on = [x for x in level[k][:n] if x > AUDIBLE_DB]
        usual[k] = float(np.median(on)) if on else 0.0

    def db(k, i):
        return level[k][i] if i < len(level[k]) else -99.0

    def stands(k, i):      # how much louder than its own usual
        return db(k, i) - usual[k]

    def count(k, i):
        return len(per_bar[k][i])

    def audible(k, i):
        return db(k, i) > max(AUDIBLE_DB, loudest[i] - AUDIBLE_GAP)

    def playing(k, i):
        return count(k, i) >= BUSY and audible(k, i)

    def rank(k, i):        # melody before support, hook first, guitar second, then standing out and busy
        return (k not in SUPPORT, i in hook_bar[k], k == "guitar", stands(k, i) / 6.0 + 0.3 * min(1.0, count(k, i) / 8.0))

    # the song map, plus the stretches it leaves out (led by the guitar)
    spans = sorted((s_.start_bar, min(s_.end_bar, n), s_.name) for s_ in sections if min(s_.end_bar, n) > s_.start_bar)
    filled, at = [], 0
    for a, b, name in spans:
        if a > at:
            filled.append((at, a, ""))
        filled.append((max(a, at), b, name))
        at = max(at, b)
    if at < n:
        filled.append((at, n, ""))

    choice: list[str] = ["guitar"] * n
    changed: list[str] = []
    for a, b, name in filled:
        if b <= a:
            continue
        score = {k: _lead_scores(v[0], v[1], usual[k], hook[k], bars, a, b) + (GUITAR_EDGE if k == "guitar" else 0.0)
                 for k, v in cand.items()}
        melodic = [k for k in cand if k not in SUPPORT and score[k] > -90]
        pool = melodic or [k for k in cand if score[k] > -90]
        lead = max(pool, key=lambda k: score[k]) if pool else "guitar"
        if lead != "guitar":
            if name:
                changed.append(f"{name}: {KIND_ES.get(lead, lead)}")
            _match_riff_pitches(cand[lead][0], groups[lead], groups["guitar"], bars, a, b)
        prev = lead
        for i in range(a, b):
            lead_ok = count(lead, i) >= SPARSE and audible(lead, i)
            hooked = [k for k in cand if k != lead and k not in SUPPORT and i in hook_bar[k] and playing(k, i)
                      and stands(k, i) >= stands(lead, i) - HOOK_DB]
            if lead_ok and (i in hook_bar[lead] or not hooked):
                use = lead
            elif hooked:
                use = prev if prev in hooked else max(hooked, key=lambda k: rank(k, i))
            elif lead_ok:
                use = lead
            else:
                busy = [k for k in cand if k != lead and playing(k, i)]
                melodic_busy = [k for k in busy if k not in SUPPORT]
                if melodic_busy:
                    busy = melodic_busy           # the bass only when no melodic instrument is playing
                if prev in busy:
                    use = prev
                elif busy:
                    use = max(busy, key=lambda k: rank(k, i))
                elif count(lead, i):
                    use = lead
                else:
                    some = [k for k in cand if count(k, i) and audible(k, i)]
                    use = max(some, key=lambda k: rank(k, i)) if some else lead
            choice[i] = use
            prev = use

    # a one-bar change that is not a hook goes back to its neighbours: a melody borrowed for a bar the
    # lead plays a little in, or the bass for a single bar of rest (one bar of rest is music)
    for i in range(1, n - 1):
        c, left, right = choice[i], choice[i - 1], choice[i + 1]
        if c != left and left == right and (c in SUPPORT or (i not in hook_bar[c] and count(left, i) >= 1)):
            choice[i] = left

    g_pitches = [max(e.pitches) for e in guitar if e.pitches]
    g_med = float(np.median(g_pitches)) if g_pitches else None
    out: list[Ev] = []
    took: dict[str, int] = {}
    turns, i = 0, 0
    while i < n:
        j = i
        while j + 1 < n and choice[j + 1] == choice[i]:
            j += 1
        k = choice[i]
        run = [e for bar in range(i, j + 1) for e in per_bar[k][bar]]
        if run:
            if k != "guitar" and g_med is not None:
                ps = [max(e.pitches) for e in run if e.pitches]
                shift = 12 * round((g_med - float(np.median(ps))) / 12) if ps else 0
                if shift:
                    for e in run:
                        e.pitches = tuple(int(p) + shift for p in e.pitches)
            for e in run:
                e.src = k
            out.extend(run)
            took[k] = took.get(k, 0) + sum(1 for bar in range(i, j + 1) if per_bar[k][bar])
            turns += 1
        i = j + 1
    out.sort(key=lambda e: e.t)
    rest = ", ".join(f"{KIND_ES.get(k, k)} {v}" for k, v in sorted(took.items(), key=lambda kv: -kv[1]) if k != "guitar")
    progress("guitar", 95, f"Guitarra arcade: la guitarra lleva {took.get('guitar', 0)} compases"
                           + (f"; {rest}" if rest else "") + f"; {max(0, turns - 1)} cambios de protagonista"
                           + (f" ({'; '.join(changed[:6])})" if changed else ""))
    return out


def _match_riff_pitches(evs: list[Ev], theirs, guitars, bars: list[float], a: int, b: int) -> None:
    """When another instrument plays the guitar's riff, chart it with the guitar's colours: the notes
    of the matching repetition are moved to the register the guitar riff sits in, so the hook keeps
    one colour whoever is playing it."""
    mine = [g for g in theirs if any(a <= st < b for st in g.starts)]
    if not mine or not guitars:
        return
    for g in mine:
        best, shift = max(((riffs.match(g, h)[0], riffs.match(g, h)[1]) for h in guitars),
                          default=(0.0, 0))
        if best < 0.7 or shift == 0:
            continue
        for e in evs:
            if any(bars[st] <= e.raw < bars[min(st + g.width, len(bars) - 1)] for st in g.starts) and e.pitches:
                e.pitches = tuple(int(p) - shift for p in e.pitches)


def arcade_merge(guitar: list[Ev], fills: dict[str, tuple[list[Ev], Path]], guitar_wav: Path, beat_of, ms_of, song_end_ms: float,
                 bars_ms: list[float] | None = None, sections=None) -> list[Ev]:
    """
    One Guitar Hero part out of several stems (guitar, keys, the "other" instruments, the bass): see
    arcade_by_section. Without a song map the whole song is one section.
    """
    bars = bars_ms or [ms_of(b) for b in range(0, int(beat_of(song_end_ms)) + 5, 4)]
    if len(bars) < 2 or not fills:
        return guitar
    if not sections:
        sections = [structure.Section(start_bar=0, end_bar=len(bars) - 1, start_ms=bars[0], end_ms=bars[-1], name="")]
    return arcade_by_section(guitar, fills, guitar_wav, bars, beat_of, sections)


RING_DB = -20.0     # a note "rings" while the stem stays within this of its attack level


def ring_from_audio(evs: list[Ev], wav: Path, sr: int = 22050, hop_ms: float = 10.0):
    """How long each onset audibly rings on the stem itself (RMS envelope, until it drops RING_DB
    below the attack or the next onset arrives) — Basic Pitch ends its notes early on a decaying
    bass and merges repeated plucks of one pitch into one long note, so it cannot decide sustains."""
    import numpy as np
    y, _ = load_audio(wav, sr, mono=True)
    y = np.asarray(y, dtype=np.float32).reshape(-1)
    hop = int(sr * hop_ms / 1000)
    n = len(y) // hop
    if n == 0 or not evs:
        return
    rms = np.sqrt(np.mean(y[: n * hop].reshape(n, hop) ** 2, axis=1) + 1e-12)
    db = 20 * np.log10(rms + 1e-9)
    ts = [e.raw for e in evs]
    for i, e in enumerate(evs):
        f0 = int(e.raw / hop_ms)
        f1 = min(n, f0 + 8)                         # the attack: loudest 80 ms after the onset
        if f0 >= n:
            continue
        peak = float(db[f0:f1].max())
        nxt = int(ts[i + 1] / hop_ms) if i + 1 < len(ts) else n
        end = f1
        while end < min(n, nxt) and db[end] >= peak + RING_DB:
            end += 1
        e.ring = max(0.0, end * hop_ms - e.raw)


LANE_SEMITONES = 2.4     # a charter spaces colours by interval: a pentatonic scale fills the five lanes


def lane_map(pitches: list[int], n_lanes: int, rare: float = 0.05) -> dict[int, int]:
    """
    pitch → lane the way a charter colours a bass line. Notes rarer than `rare` of the part take
    the colour of their nearest neighbour (octaves first); when there are more notes than colours,
    the same note name gets the same colour (octaves fold) and then the smallest groups merge into
    their neighbours. The colours themselves are spaced by interval from the lowest common note
    (E→green, A→yellow, B→blue: a pentatonic riff fills the five lanes) — unless two groups would
    collide, in which case they are simply ranked from green up.
    """
    counts = collections.Counter(pitches)
    if not counts:
        return {}
    total = sum(counts.values())
    group_of = {p: p for p in counts}          # pitch → representative pitch
    gcount = dict(counts)

    def merge(p, into):
        for q, g in group_of.items():
            if g == p:
                group_of[q] = into
        gcount[into] = gcount.get(into, 0) + gcount.pop(p)

    def nearest(p, pool):
        return min((q for q in pool if q != p), key=lambda q: (abs(q - p), q))

    # 1. rare notes → nearest common note (octaves preferred over far neighbours)
    common = [p for p in counts if counts[p] >= max(2, rare * total)]
    for p in sorted(counts, key=lambda p: counts[p]):
        if p in common or len(gcount) <= 1:
            continue
        pool = [q for q in gcount if q != p and q in common] or [q for q in gcount if q != p]
        if not pool:
            continue
        oct_ = [q for q in pool if abs(q - p) % 12 == 0]
        into = nearest(p, oct_) if oct_ else nearest(p, pool)
        merge(p, into)
    # 2. too many colours: the same note name gets the same colour (every octave pair folds onto
    #    its more common member — charters keep that consistent for the whole part)
    if len(gcount) > n_lanes:
        for p in sorted(gcount, key=lambda p: -gcount[p]):
            if p not in gcount:
                continue
            for q in sorted(gcount):
                if q != p and q in gcount and abs(q - p) % 12 == 0:
                    merge(q, p)
    # 3. still too many: the smallest group joins its nearest neighbour
    while len(gcount) > n_lanes:
        p = min(gcount, key=lambda p: (gcount[p], p))
        merge(p, nearest(p, gcount))
    # 4. colours: by interval from the lowest group (folded into one octave), else by rank
    order = sorted(gcount)                       # low → green
    lo = order[0]
    by_interval = {}
    for g in order:
        d = g - lo
        if d >= 12 or d < 0:
            d %= 12
        by_interval[g] = int(min(n_lanes - 1, max(0, round(d / LANE_SEMITONES))))
    if len(set(by_interval.values())) == len(order):
        lane_of_group = by_interval
    else:
        lane_of_group = {g: i for i, g in enumerate(order)}
    return {p: lane_of_group[group_of[p]] for p in counts}


ONSET_LADDER = {"bass": (0.35, 0.25, 0.15), "guitar": (0.35, 0.25, 0.15), "other": (0.45, 0.35, 0.25)}

# Bass: the onset model's confidence depends on the recording. A modern bass stem lights it up at
# 0.25–0.35; the upright bass of a 50s mono recording (Chuck Berry, Elvis, Little Richard) barely
# reaches 0.03–0.10, and with the old ladder the part came out with a note every few bars. Measured on
# 16 official cumbia / rock and roll charts: the strictest threshold that gives a bass line's density
# (BASS_MIN_PER_BEAT notes per beat), loosened further while that adds under BASS_SATURATE more notes,
# reaches onset F1 0.78 (the old rule 0.67, the best threshold per song 0.83).
BASS_LADDER = (0.35, 0.25, 0.15, 0.10, 0.06, 0.03)
BASS_MIN_PER_BEAT = 0.9
BASS_SATURATE = 0.08


def bass_threshold(found: dict, bpm: float) -> float:
    """The onset threshold for a bass stem from the onsets found at each rung of BASS_LADDER."""
    loose = sorted(found[BASS_LADDER[-1]])
    if len(loose) < 2:
        return BASS_LADDER[2]
    beats = max(1.0, (loose[-1] - loose[0]) * bpm / 60.0)        # times are in seconds
    dens = {t: len(found[t]) / beats for t in BASS_LADDER}
    i = next((k for k, t in enumerate(BASS_LADDER) if dens[t] >= BASS_MIN_PER_BEAT), len(BASS_LADDER) - 1)
    while i + 1 < len(BASS_LADDER) and dens[BASS_LADDER[i + 1]] <= dens[BASS_LADDER[i]] * (1 + BASS_SATURATE):
        i += 1
    return BASS_LADDER[i]


def strum_events(wav: Path, bpm: float, device: str, is_bass: bool, kind: str | None = None) -> tuple[list[Ev], list]:
    """STRUM's onset CRNN on the stem plus one Basic Pitch pass (the pitches decide the lanes here;
    STRUM's own learned fret head is not used — it agrees with real charts less often than a
    pitch-based colouring does).

    The onset CRNN's peak threshold is chosen per song: the strictest of a ladder that still keeps
    at least half of the onsets the next looser one finds (measured on real charts: 0.35 for bass
    and 0.45 for guitar are best on most stems, but a quiet or odd stem needs a looser one or the
    part comes out empty — STRUM's own default is a permissive 0.15)."""
    import numpy as np
    from src.inference.guitar_hybrid_v2 import _get_hybrid_charter
    import librosa
    kind = kind or ("bass" if is_bass else "guitar")
    lo, hi = (24, 67) if is_bass else (36, 88)
    env = {"STRUM_BP_MIN_PITCH": str(lo), "STRUM_BP_MAX_PITCH": str(hi), "STRUM_GUITAR_LATENCY_MS": LATENCY_MS}
    old = {k: os.environ.get(k) for k in list(env) + ["STRUM_GUITAR_PEAK_THR"]}
    os.environ.update(env)
    os.environ.pop("STRUM_GUITAR_PEAK_THR", None)
    try:
        audio, _ = librosa.load(str(wav), sr=22050, mono=True)
        rms = float(np.sqrt(np.mean(audio.astype(np.float32) ** 2)))
        if 1e-8 < rms < 0.05:                       # same normalisation STRUM applies to quiet stems
            audio = (audio * min(0.05 / rms, 500.0)).astype(np.float32)
            peak = float(np.abs(audio).max())
            if peak > 1.0:
                audio = (audio / peak).astype(np.float32)
        ch = _get_hybrid_charter(device=device)
        if kind == "bass":
            found = {t: ch.detect_onsets(audio, threshold=t) for t in BASS_LADDER}
            counts = {t: len(v) for t, v in found.items()}
            thr = bass_threshold(found, bpm)
        else:
            ladder = ONSET_LADDER[kind]
            counts = {t: len(ch.detect_onsets(audio, threshold=t)) for t in ladder}
            thr = ladder[-1]
            for k, t in enumerate(ladder[:-1]):
                if counts[t] >= 0.5 * counts[ladder[k + 1]] and counts[t] > 0:
                    thr = t
                    break
        progress("bass" if is_bass else "guitar", 30, f"Umbral de ataques {thr:.2f} ({counts[thr]} ataques)")
        times = found[thr] if kind == "bass" else ch.detect_onsets(audio, threshold=thr)
        pn = bp_predict(wav, min_amplitude=0.3, min_pitch=lo, max_pitch=hi)
    finally:
        for k, v in old.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v
    evs = [Ev(float(t) * 1000.0, []) for t in sorted(times)]
    return evs, pn


def keys_events(wav: Path, device: str) -> tuple[list[Ev], list]:
    """Basic Pitch on the keys stem (piano range, notes ≥ 0.4 amplitude); notes that start within
    80 ms of each other are one onset (a chord)."""
    old = {k: os.environ.pop(k, None) for k in ("STRUM_BP_MIN_PITCH", "STRUM_BP_MAX_PITCH")}
    try:
        pn = bp_predict(wav, min_amplitude=0.4, min_pitch=21, max_pitch=108)
    finally:
        for k, v in old.items():
            if v is not None:
                os.environ[k] = v
    evs: list[Ev] = []
    for n in sorted(pn, key=lambda p: p.t_start):
        t = n.t_start * 1000
        if evs and t - evs[-1].t < 80:
            e = evs[-1]
            e.pitches = tuple(sorted(set(e.pitches) | {int(n.midi)}))
            e.ring = max(e.ring, n.t_end * 1000 - e.t)
            continue
        evs.append(Ev(t, [], n.t_end * 1000 - t, [int(n.midi)]))
    return evs, pn


def lane_maps(evs: list[Ev], sections, locked: set[int] | None = None):
    """
    pitch → lane for the whole part, plus a map of its own for each kind of section whose notes
    really sit somewhere else. Real charters do exactly that — on the bench, «Amber» and «Take On Me»
    change their lane map by section, which is most of why a single map for the whole song only
    matched 1 colour in 10 — but the riff's own notes keep one colour from start to finish so the
    hook does not change colour halfway through the song.
    """
    base = lane_map([p for e in evs for p in e.pitches], 5)
    maps: dict[int, dict[int, int]] = {}
    keep = locked or set()
    if sections:
        by_cls: dict[int, list[int]] = {}
        for e in evs:
            s_ = section_at(e.t, sections)
            if s_ is not None and e.pitches:
                by_cls.setdefault(s_.cls, []).extend(e.pitches)
        for cls, pitches in by_cls.items():
            if len(pitches) < LANE_MAP_MIN:
                continue
            cm = lane_map(pitches, 5)
            cm = {p: (base[p] if p in keep and p in base else l) for p, l in cm.items()}
            moved = sum(1 for p in pitches if cm.get(p) != base.get(p))
            if moved >= LANE_MAP_CHANGE * len(pitches):
                maps[cls] = cm

    def lane_of(pitch: int, ms: float):
        s_ = section_at(ms, sections) if sections else None
        m = maps.get(s_.cls) if s_ is not None else None
        if m is not None and pitch in m:
            return m[pitch]
        return base.get(pitch)
    return lane_of, len(maps)


def assign_lanes(evs: list[Ev], inst: str, sections=None, locked: set[int] | None = None):
    """Expert lanes from the pitches: the same note is always the same colour (see lane_map); a
    guitar chord is its root's colour plus the next one(s) up (GR, RY, YB…); an onset without a
    pitch keeps the previous colour."""
    lane_of, n_maps = lane_maps(evs, sections, locked)
    prev = None
    for e in evs:
        lanes = sorted({l for l in (lane_of(p, e.t) for p in e.pitches) if l is not None})
        if not lanes:
            lanes = [prev] if prev is not None else [0]
        if inst == "guitar" and e.chord > 1 and len(lanes) == 1:
            n = min(CHORD_MAX["guitar"], e.chord)
            lo = min(lanes[0], 5 - n)
            lanes = list(range(lo, lo + n))
        e.lanes = lanes
        prev = lanes[0]
    squeeze_lanes(evs, inst, "expert")
    return lane_of, n_maps


MOTION_GAP_BEATS = 2.0       # notes further apart than this are not one figure
BASS_MOTION = True
BASS_CONTOUR = True          # also turn round a colour that moves against the pitch (cumbia 0.50 → 0.61)


def bass_motion(evs: list[Ev]) -> int:
    """
    A bass figure moves: root–octave bounces (cumbia, disco), root–fifth, boogie walks. When the
    pitch changes but the colour map gave both notes the same colour — octaves fold onto one colour,
    rare notes merge into a neighbour — the figure turns into one repeated button. Charters never do
    that (on 16 official cumbia / rock and roll charts the colour changes on 85 % of consecutive
    notes), so the second note steps one colour the way the pitch went (the other way at the edge).
    Returns how many notes moved.
    """
    moved = 0
    prev = None
    for e in evs:
        if len(e.lanes) != 1 or not e.pitches:
            prev = None
            continue
        if prev is not None and e.pitches[0] != prev.pitches[0] and e.beat - prev.beat <= MOTION_GAP_BEATS:
            up = e.pitches[0] > prev.pitches[0]
            backwards = BASS_CONTOUR and e.lanes != prev.lanes and (e.lanes[0] > prev.lanes[0]) != up
            if e.lanes == prev.lanes or backwards:
                lane = prev.lanes[0] + (1 if up else -1)
                if not 0 <= lane <= 4:
                    lane = prev.lanes[0] - (1 if up else -1)
                e.lanes = [lane]
                moved += 1
        prev = e
    return moved


def squeeze_lanes(evs: list[Ev], inst: str, diff: str):
    """Lower difficulties keep Expert's colours but fewer of them (medium 4, easy 3 — keys keep
    all five), smaller chords (keys keep the top notes, strings the root) and legal shapes."""
    n = 5 if inst == "keys" else N_LANES[diff]
    cmax = CHORD_MAX[inst] if diff == "expert" else 3 if inst == "keys" and diff == "hard" else 2 if diff in ("hard", "medium") else 1
    squeeze = {5: {}, 4: {4: 3}, 3: {3: 2, 4: 2}}[n]
    for e in evs:
        e.lanes = sorted(set(squeeze.get(l, l) for l in e.lanes))
        if len(e.lanes) > cmax:
            e.lanes = e.lanes[-cmax:] if inst == "keys" else e.lanes[:cmax]
        e.lanes = legal_chord(e.lanes, diff)


def legal_chord(lanes: list[int], diff: str) -> list[int]:
    """C3 / Rock Band chord shapes: no green+orange 3-chords, hard has no GO, medium no GB/GO/RO."""
    lanes = sorted(set(lanes))
    if diff == "easy" or len(lanes) == 1:
        return lanes[:1]
    if len(lanes) >= 3:
        if diff != "expert":
            lanes = [lanes[0], lanes[-1]]
        elif 0 in lanes and 4 in lanes:
            lanes = [l for l in lanes if l != 4]
    if len(lanes) == 2:
        pair = (lanes[0], lanes[1])
        if diff == "hard" and pair == (0, 4):
            return [0, 3]
        if diff == "medium" and pair in ((0, 3), (0, 4), (1, 4)):
            return [lanes[0]]
    return lanes


def thin(evs: list[Ev], diff: str, inst: str) -> list[Ev]:
    """Which Expert onsets survive on a lower difficulty. The rules were fitted on real charts
    (they rebuild the real Hard / Medium / Easy from the real Expert with F1 ≈ 0.93 / 0.88 / 0.77):
    Hard keeps beats, 8ths and triplets and drops 16th runs; Medium keeps beats, anything that
    stands 1–1¼ beats clear of the last kept note and the last note before a rest; Easy keeps the
    strong beats (1 and 3), notes 2–3 beats clear and phrase-ending notes."""
    if diff == "expert":
        return list(evs)
    kept: list[Ev] = []
    last = -1e9
    for i, e in enumerate(evs):
        gap = e.beat - last + 0.01
        g = e.grid
        before_rest = i + 1 == len(evs) or evs[i + 1].beat - e.beat >= 0.99
        if diff == "hard":
            ok = g in ("beat", "8th", "trip") or gap >= 0.5
        elif diff == "medium":
            ok = g in ("beat", "trip") or gap >= (1.25 if inst == "bass" else 1.0) or before_rest
        else:
            strong = g == "beat" and int(round(e.beat)) % 2 == 0
            ok = strong or gap >= (2.0 if inst == "keys" else 3.0) or before_rest
        if ok:
            kept.append(e)
            last = e.beat
    return kept


HOPO_MAX_BEATS = {"expert": 0.5, "hard": 0.5, "medium": 0.0, "easy": 0.0}   # Guitar Hero: forced HOPO up to an 8th apart
HOPO_MAX_MS = 350.0
# slides as HOPO chains add notes real charts do not have (bench: bass F1 0.95 → 1.00 and guitar
# 0.87 → 0.92 without them), so they are opt-in (--slides)
SLIDES = False


def mark_hopos(kept: list[Ev], diff: str, ms_of) -> list[bool]:
    """Guitar Hero feel: a single note that follows another note within an 8th (and 350 ms) on a
    different colour is a hammer-on / pull-off — chains included, and the first note after a
    chord too. Chords and repeated colours strum."""
    limit = HOPO_MAX_BEATS.get(diff, 0.0)
    out = [False] * len(kept)
    for i in range(1, len(kept)):
        e, prev = kept[i], kept[i - 1]
        if limit <= 0 or len(e.lanes) != 1 or e.lanes == prev.lanes:
            continue
        gap_beats = e.beat - prev.beat
        if gap_beats <= limit + 0.01 and (e.t - prev.t) <= HOPO_MAX_MS:
            out[i] = True
    return out


def slide_notes(e: Ev, nxt_t: float, lane_of_pitch, diff: str, ms_of) -> list[tuple[float, int]]:
    """A slide charted the arcade way: HOPO notes stepping through the colours between the note and
    where it slides to, the last one on the target colour when the target pitch begins."""
    if e.slide is None or diff in ("medium", "easy") or not e.lanes or not SLIDES:
        return []
    tgt_pitch, tgt_ms = e.slide
    tgt_lane = lane_of_pitch(tgt_pitch)
    if tgt_lane is None or tgt_lane == e.lanes[0]:
        return []
    beat_ms = 60_000.0 / bpm_at(ms_of, e.beat)
    step_min = beat_ms / 4
    lanes = list(range(e.lanes[0], tgt_lane, 1 if tgt_lane > e.lanes[0] else -1))[1:] + [tgt_lane]
    end = min(tgt_ms, nxt_t - step_min)
    if end - e.t < step_min * len(lanes):
        lanes = lanes[-max(1, int((end - e.t) // step_min)):]
        if end - e.t < step_min:
            return []
    times = [e.t + (end - e.t) * (k + 1) / len(lanes) for k in range(len(lanes))]
    return list(zip(times, lanes))


SUSTAIN_MIN = {"expert": 0.5, "hard": 1.0, "medium": 1.75, "easy": 1.75}   # beats; measured on real charts
SUSTAIN_MIN_KEYS = {"expert": 0.5, "hard": 0.75, "medium": 0.75, "easy": 0.75}


def expert_sustains(evs: list[Ev], ms_of):
    """A note holds while it rings, ending a 1/16 before the next note; shorter than a 1/8 → tap."""
    for i, e in enumerate(evs):
        beat_ms = 60_000.0 / bpm_at(ms_of, e.beat)
        nxt = evs[i + 1].t if i + 1 < len(evs) else e.t + 4 * beat_ms
        dur = min(max(0.0, nxt - beat_ms / 4 - e.t), e.ring)
        e.sus = round(dur, 1) if dur >= beat_ms / 2 - 5 else 0.0


def sustain_for(e: Ev, diff: str, inst: str, ms_of) -> float:
    """Lower difficulties keep the Expert length but only for long notes (a tap on Expert is never
    a sustain below it, and Hard drops sustains under a beat, Medium / Easy under 1¾ beats)."""
    beat_ms = 60_000.0 / bpm_at(ms_of, e.beat)
    thr = (SUSTAIN_MIN_KEYS if inst == "keys" else SUSTAIN_MIN)[diff] * beat_ms - 5
    return e.sus if e.sus >= thr else 0.0


def drop_ghost_notes(evs: list[Ev], pn) -> list[Ev]:
    """A bass onset on a 16th inside a 16th-note run that Basic Pitch hears no new note at is a
    ghost note (a muted pluck) — charters leave those out (on real charts 9 in 10 such onsets are
    not charted; a repeated pluck of one pitch on 8ths, which Basic Pitch also misses, is kept)."""
    import numpy as np
    if not pn:
        return evs
    starts = np.sort(np.array([p.t_start * 1000 for p in pn]))
    keep = []
    for i, e in enumerate(evs):
        if e.grid == "16th" and 0 < i < len(evs) - 1 and e.beat - evs[i - 1].beat < 0.3 and evs[i + 1].beat - e.beat < 0.3:
            k = np.searchsorted(starts, e.t)
            near = (k < len(starts) and abs(starts[k] - e.t) <= 80) or (k > 0 and abs(starts[k - 1] - e.t) <= 80)
            if not near:
                continue
        keep.append(e)
    return keep


GRID_PHASE_MIN = 30          # onsets needed to trust a measured delay
GRID_PHASE_MAX_MS = 70.0     # never move a part further than this


def grid_phase(evs: list[Ev], beat_of, ms_of) -> float:
    """
    How late the onset model fires on this stem (ms): most bass notes fall on beats and 8ths, so the
    delay is where the onsets pile up around the 8th-note lines. A round, soft bass attack (cumbia's
    thumb, a muted rockabilly upright) trips the model 20–40 ms late; measured on 16 official charts
    the delay goes from +2 to +38 ms depending on the song, so it is measured, not assumed. Without it
    a third of the notes stayed off the grid (snapping only reaches 35 ms) and the figures broke.
    """
    import numpy as np
    res = []
    for e in evs:
        b = beat_of(e.raw)
        line = round(b * 2) / 2
        d = e.raw - ms_of(line)
        if abs(d) <= 90:
            res.append(d)
    if len(res) < GRID_PHASE_MIN:
        return 0.0
    # the mode of the residuals (2 ms bins, smoothed ±6 ms): the bulk of the notes, not the stragglers
    hist, edges = np.histogram(res, bins=np.arange(-90, 92, 2))
    smooth = np.convolve(hist, np.ones(7), mode="same")
    peak = float(edges[int(np.argmax(smooth))] + 1)
    near = [d for d in res if abs(d - peak) <= 15]
    shift = float(np.median(near)) if near else peak
    return float(np.clip(shift, -GRID_PHASE_MAX_MS, GRID_PHASE_MAX_MS)) if abs(shift) >= 4 else 0.0


LEARNED: dict = {}        # cmd_run: {"on", "sigs", "ms_of"}; "used" = parts reduced by the model


def learned_lower(inst: str, onsets: list[dict], beat_of, ms_of) -> dict | None:
    """Hard / Medium / Easy chords per Expert onset from the model learned on official charts
    (learned_reducer.py, the same one the editor uses), or None → the rules."""
    if not LEARNED.get("on") or ms_of is None:
        return None
    import learned_reducer
    res = learned_reducer.decide(inst, onsets, beat_of, ms_of, LEARNED.get("sigs") or [(0.0, 4.0)])
    if res is None:
        err = learned_reducer.error()
        if err and not LEARNED.get("warned"):
            LEARNED["warned"] = True
            emit(stage="warn", pct=0, msg=f"Dificultades con las reglas: el modelo aprendido no se pudo usar ({err})")
        return None
    LEARNED.setdefault("used", set()).add(inst)
    return res


def learned_kept(evs: list[Ev], chords: list) -> list[Ev]:
    """The Expert onsets the model keeps on a difficulty, with the chord it gave each one."""
    kept = []
    for e, c in zip(evs, chords):
        if c:
            k = e.clone()
            k.lanes = list(c)
            kept.append(k)
    return kept


def build_chart(evs: list[Ev], inst: str, beat_of, ms_of, pn=None, sections=None,
                bars_ms: list[float] | None = None) -> dict:
    """Expert + thinned lower difficulties as {diff: [{t, len, lane}]}."""
    if inst == "bass":
        shift = grid_phase(evs, beat_of, ms_of)
        if shift:
            for e in evs:
                e.raw -= shift
            progress(inst, 91, f"Bajo: ataques {shift:+.0f} ms respecto a la rejilla, corregido")
    snap = dict(snap_ms=BASS_SNAP_MS, divisions=BASS_DIVISIONS) if inst == "bass" else {}
    evs = place_on_grid(evs, beat_of, ms_of, **snap)
    if inst == "bass":
        evs = drop_ghost_notes(evs, pn)
    locked = riff_pitches(evs, bars_ms, beat_of) if bars_ms else set()
    if bars_ms:
        evs = unify_repeats(evs, inst, bars_ms, beat_of, ms_of, sections)
        evs = place_on_grid(evs, beat_of, ms_of, **snap)      # the notes the voting added get their grid too
    lane_of, n_maps = assign_lanes(evs, inst, sections, locked)   # colours decided once, on Expert
    if inst == "bass" and BASS_MOTION:
        bass_motion(evs)
    if n_maps:
        progress(inst, 96, f"{KIND_ES[inst].capitalize()}: {n_maps} secciones con colores propios")
    expert_sustains(evs, ms_of)
    exp_hopo = mark_hopos(evs, "expert", ms_of) if inst in ("guitar", "bass") else [False] * len(evs)
    learned = learned_lower(inst, [{"t": e.t, "end": e.t + sustain_for(e, "expert", inst, ms_of), "lanes": sorted(e.lanes),
                                    "hopo": h} for e, h in zip(evs, exp_hopo)], beat_of, ms_of)
    if learned:
        progress(inst, 97, f"{KIND_ES[inst].capitalize()}: Hard / Medium / Easy con el modelo aprendido de los charts oficiales")
    out = {}
    for diff in ("expert", "hard", "medium", "easy"):
        if diff != "expert" and learned:
            kept = learned_kept(evs, learned[diff])
        else:
            kept = [e.clone() for e in thin(evs, diff, inst)]
            squeeze_lanes(kept, inst, diff)
        hopos = mark_hopos(kept, diff, ms_of) if inst in ("guitar", "bass") else [False] * len(kept)
        full = []
        for i, e in enumerate(kept):
            ln = sustain_for(e, diff, inst, ms_of)
            slides = slide_notes(e, kept[i + 1].t if i + 1 < len(kept) else e.t + 4000,
                                 lambda p, t=e.t: lane_of(p, t), diff, ms_of) if inst in ("guitar", "bass") else []
            if slides:
                ln = 0.0                            # the slide steps replace the sustain
            for l in e.lanes:
                full.append({"t": round(e.t, 1), "len": ln, "lane": l, "vel": 100, "hopo": hopos[i], "strum": False, "src": e.src})
            for st, sl in slides:
                full.append({"t": round(st, 1), "len": 0.0, "lane": sl, "vel": 100, "hopo": True, "strum": False, "src": e.src, "slide": True})
        full.sort(key=lambda r: (r["t"], r["lane"]))
        out[diff] = full
    return out


QUIET_GUITAR_DB = 15.0    # a bar this far under the guitar's own loud bars: the guitar is resting…
REST_MIN_BARS = 4         # …when it lasts a phrase: a soft bar on its own is still guitar


def rest_with_guitar(rows: list[dict], bars_ms: list[float], guitar_db: list[float]) -> tuple[list[dict], int]:
    """
    Fretformer 3's guitar without what it wrote while the guitar rests: there it charts whoever plays —
    in the bench those notes match the official KEYS chart (Adele 99 %, Rock the Casbah 70 %, Take On Me
    69 %). guitar_db: loudness per bar of the separated guitar. Onsets F1 against the official charts
    (tools/bench/guitar_rest_eval.py): 8 bench songs 0.713 → 0.737, 24 others 0.785 → 0.790, worst song
    −0.002. Returns the rows left and how many notes went; everything stays when
    next to nothing would be left (the separation did not find the guitar).
    """
    import numpy as np
    n = min(len(bars_ms) - 1, len(guitar_db))
    if n <= 0:
        return rows, 0
    db = np.asarray(guitar_db[:n], dtype=float)
    quiet = db <= np.percentile(db, 90) - QUIET_GUITAR_DB
    i = 0
    while i < n:
        j = i
        while j < n and quiet[j] == quiet[i]:
            j += 1
        if quiet[i] and j - i < REST_MIN_BARS:
            quiet[i:j] = False
        i = j
    kept = [r for r in rows if not quiet[min(n - 1, max(0, bisect.bisect_right(bars_ms, r["t"]) - 1))]]
    if len(kept) < max(20, len(rows) // 5):
        return rows, 0
    return kept, len(rows) - len(kept)


DEAD_MIN_BARS = 2         # Fretformer bars with ≤ 1 note in a row before the arcade guitar fills them
DEAD_LOUD_DB = 12.0       # …while the mix is within this of its loud bars (the band is playing)


def fill_dead_stretches(base: list[dict], arcade: list[dict], bars_ms: list[float], mix_db: list[float]) -> tuple[list[dict], int]:
    """
    Fretformer's guitar (base) with the arcade guitar's notes put into the stretches it leaves empty
    (DEAD_MIN_BARS or more bars with at most one note while the band plays). Bench (8 songs): empty
    bars per song 20 → 3.6 and the longest run 6 → 1.3 bars, onsets F1 against the official charts
    0.65 → 0.62. Returns the merged Expert rows and how many bars were filled.
    """
    import numpy as np
    n = len(bars_ms) - 1
    if n <= 0:
        return base, 0
    count = [0] * n
    last = None
    for r in sorted(base, key=lambda r: r["t"]):
        if last is not None and r["t"] - last <= 10:
            continue
        last = r["t"]
        i = bisect.bisect_right(bars_ms, r["t"]) - 1
        if 0 <= i < n:
            count[i] += 1
    db = np.array(list(mix_db[:n]) + [-99.0] * max(0, n - len(mix_db)))
    loud = np.percentile(db[db > -90], 75) if np.any(db > -90) else 0.0
    dead = [bool(db[i] > loud - DEAD_LOUD_DB and count[i] <= 1) for i in range(n)]
    fill: set[int] = set()
    i = 0
    while i < n:
        if dead[i]:
            j = i
            while j < n and dead[j]:
                j += 1
            if j - i >= DEAD_MIN_BARS:
                fill.update(range(i, j))
            i = j
        else:
            i += 1
    extra = [dict(r) for r in arcade if (bisect.bisect_right(bars_ms, r["t"]) - 1) in fill]
    merged = sorted([dict(r) for r in base] + extra, key=lambda r: (r["t"], r["lane"]))
    return merged, len(fill)


def chart_from_expert(rows: list[dict], inst: str, beat_of, ms_of) -> dict:
    """Four difficulties from an Expert whose colours are already decided (Fretformer + fills): Expert
    as it is (on the grid), Hard / Medium / Easy with the same thinning, colour squeeze, HOPO and
    sustain rules as our own guitar."""
    evs: list[Ev] = []
    hopo_at: set[float] = set()                       # Expert keeps the HOPOs / taps it came with…
    strum_at: set[float] = set()                      # …and the strums the game would take for HOPOs
    force_at: set[float] = set()                      # HOPOs only because of a marker: what the reducer learned from
    for r in sorted(rows, key=lambda r: (r["t"], r["lane"])):
        if evs and r["t"] - evs[-1].t <= 10:
            evs[-1].lanes = sorted(set(evs[-1].lanes) | {int(r["lane"])})
            evs[-1].sus = max(evs[-1].sus, float(r.get("len", 0.0)))
            continue
        e = Ev(r["t"], [int(r["lane"])])
        e.sus = float(r.get("len", 0.0))
        e.src = r.get("src", "fretformer")
        evs.append(e)
        if r.get("hopo") or r.get("tap"):
            hopo_at.add(round(e.raw, 1))
            if r.get("force", True) or r.get("tap"):
                force_at.add(round(e.raw, 1))
        elif r.get("strum"):
            strum_at.add(round(e.raw, 1))
    evs = place_on_grid(evs, beat_of, ms_of)
    for e in evs:
        # the grid position only feeds the thinning: Fretformer's notes already sit on its own beat grid,
        # and snapping them again to ours made sections differ (bench: section repeat 0.66 → 0.60)
        e.t = e.raw
    learned = learned_lower(inst, [{"t": e.t, "end": e.t + e.sus, "lanes": sorted(e.lanes), "hopo": round(e.raw, 1) in force_at,
                                    "strum": round(e.raw, 1) in strum_at} for e in evs], beat_of, ms_of)
    if learned:
        progress(inst, 97, f"{KIND_ES[inst].capitalize()}: Hard / Medium / Easy con el modelo aprendido de los charts oficiales")
    out = {}
    for diff in ("expert", "hard", "medium", "easy"):
        if diff != "expert" and learned:
            kept = learned_kept(evs, learned[diff])
        else:
            kept = [e.clone() for e in thin(evs, diff, inst)]
            if diff != "expert":
                squeeze_lanes(kept, inst, diff)
        hopos = [round(e.raw, 1) in hopo_at for e in kept] if diff == "expert" else mark_hopos(kept, diff, ms_of)
        full = []
        for i, e in enumerate(kept):
            ln = e.sus if diff == "expert" else sustain_for(e, diff, inst, ms_of)
            for l in e.lanes:
                full.append({"t": round(e.t, 1), "len": round(ln, 1), "lane": l, "vel": 100, "hopo": bool(hopos[i]),
                             "strum": diff == "expert" and round(e.raw, 1) in strum_at, "src": e.src, "exact": True})
        full.sort(key=lambda r: (r["t"], r["lane"]))
        out[diff] = full
    return out


# ── run ──────────────────────────────────────────────────────────────────

DIFFS = {"easy": 60, "medium": 72, "hard": 84, "expert": 96}
TOM_MARKERS = {110: 2, 111: 3, 112: 4}


def load_tempo(path: str | None, tpb_out: int = 480) -> list[dict]:
    """
    The chart's tempo map as segments for STRUM: [{tick (at tpb_out), bpm, ms}]. Consecutive changes
    within 2 % of the running tempo are merged, so STRUM quantises each real tempo region on its
    own grid without one segment per bar.
    """
    if not path or not Path(path).exists():
        return []
    d = read_json(Path(path))
    tpb = int(d.get("ticks_per_beat") or 480)
    segs = []
    for e in d.get("events", []):
        bpm, tick, ms = float(e["bpm"]), int(e["tick"]), float(e["ms"])
        if segs and abs(bpm - segs[-1]["bpm"]) <= 0.02 * segs[-1]["bpm"]:
            continue
        segs.append({"tick": int(round(tick * tpb_out / tpb)), "bpm": bpm, "ms": ms})
    if not segs or segs[0]["tick"] != 0:
        segs.insert(0, {"tick": 0, "bpm": segs[0]["bpm"] if segs else 120.0, "ms": 0.0})
    return segs


def load_signatures(path: str | None) -> list[tuple[float, float]]:
    """Time signatures of the chart as [(quarter position, quarters per bar)] — 4/4 is (0, 4), 6/8 is
    (0, 3). Bars are what the whole song map is built on, so a 3/4 song must not be cut in fours."""
    if not path or not Path(path).exists():
        return [(0.0, 4.0)]
    d = read_json(Path(path))
    tpb = int(d.get("ticks_per_beat") or 480)
    out = []
    for e in d.get("signatures", []):
        num, den = int(e.get("numerator", 4)), int(e.get("denominator", 4))
        out.append((int(e.get("tick", 0)) / tpb, max(0.5, num * 4.0 / max(1, den))))
    return sorted(out) or [(0.0, 4.0)]


def load_vocal_spans(path: str | None) -> list[tuple[float, float]]:
    """Where the chart already has singing (ms) — the cheapest and most exact cue there is for which
    sections are sung, and it costs nothing: the editor sends it with the tempo map."""
    if not path or not Path(path).exists():
        return []
    d = read_json(Path(path))
    return [(float(a), float(b)) for a, b in d.get("vocals", []) if float(b) > float(a)]


def structure_mix(work: Path, mix: list[Path], stems: dict) -> Path | None:
    """The audio the map is read from: the mix Demucs was given when there is one, otherwise the
    stems of the song summed together (the map needs the whole song, not one instrument)."""
    cached = work / "strum_mix.wav"
    if cached.exists():
        return cached
    srcs = list(mix) or [p for p in stems.values() if Path(p).exists()]
    if not srcs:
        return None
    out = work / "structure_mix.wav"
    sig = _stems_sig([Path(x) for x in srcs])
    man = out.with_suffix(".json")
    if out.exists() and man.exists() and read_json(man).get("sig") == sig:
        return out
    _mix_to_wav([Path(x) for x in srcs], out)
    write_json(man, {"sig": sig})
    return out


def song_map(work: Path, mix: list[Path], stems: dict, bars_ms: list[float], tempo_path: str | None,
             given_sections: str | None) -> list:
    """The song map: the one the editor sends back when the user has corrected it, or a fresh read."""
    if given_sections and Path(given_sections).exists():
        secs = structure.from_json(read_json(Path(given_sections)).get("sections", []))
        if secs:
            progress("stems", 100, f"Mapa de la canción (del chart): {structure.map_text(secs)}")
            return secs
    wav = structure_mix(work, mix, stems)
    if wav is None:
        return []
    spans = load_vocal_spans(tempo_path)
    vocal_wav = stems.get("vocals") if not spans else None
    lead = stems.get("guitar") or stems.get("keys")
    secs = structure.analyze(wav, bars_ms, vocal_spans=spans or None, vocal_wav=vocal_wav, lead_wav=lead)
    if secs:
        progress("stems", 100, f"Mapa de la canción: {structure.map_text(secs)}")
    return secs


def _riff_ev(t: float, pitches, chord: int, ring: float, like) -> "Ev":
    """A note the voting says should be there but the transcription missed."""
    e = Ev(t, [], ring, pitches)
    e.chord = max(1, int(chord))
    if like is not None:
        e.src, e.slide = like.src, like.slide
    return e


def unify_repeats(evs: list[Ev], inst: str, bars_ms: list[float], beat_of, ms_of, sections) -> list[Ev]:
    """
    What makes the part sound like the song: the riff is charted the same way every time it comes
    round, and a section is charted like the other times that section comes round. Both are the same
    operation — line up the repetitions, keep what they agree on — at two scales.
    """
    if not bars_ms or len(bars_ms) < 4:
        return evs
    phrase = structure.phrase_start_fn(sections) if sections else None
    groups = riffs.find(evs, bars_ms, beat_of)
    evs, rep = riffs.apply(groups, evs, bars_ms, beat_of, ms_of, _riff_ev, phrase_start=phrase)
    if rep.groups:
        progress(inst, 93, f"{KIND_ES[inst].capitalize()}: {rep.text('riff')}")
    if sections:
        sgroups = riffs.groups_from_sections(evs, bars_ms, beat_of, sections)
        evs, rep2 = riffs.apply(sgroups, evs, bars_ms, beat_of, ms_of, _riff_ev, phrase_start=phrase,
                                force=SECTION_FORCE, add_only=True)
        if rep2.groups:
            progress(inst, 94, f"{KIND_ES[inst].capitalize()}: {rep2.text('sección')}")
    chord_by_riff(evs)      # the voting can leave a strum as one note: the 40 % rule runs again on it
    return evs


def riff_pitches(evs: list[Ev], bars_ms: list[float], beat_of) -> set[int]:
    """The notes that belong to a repeated riff: their colour is kept the same all song long."""
    out: set[int] = set()
    if not bars_ms:
        return out
    for g in riffs.find(evs, bars_ms, beat_of):
        for slot, (rel, _c, _r, _p) in g.template.items():
            for shift in g.shifts.values():
                if rel:
                    out.add(int(rel + shift))
    return out


def section_at(ms: float, sections):
    for s_ in sections or ():
        if s_.start_ms <= ms < s_.end_ms:
            return s_
    return None


def tick_to_ms_fn(segs: list[dict], tpb: int):
    """tick → ms over the (merged) tempo segments STRUM was given."""
    def f(tick: int) -> float:
        seg = segs[0]
        for s_ in segs:
            if s_["tick"] <= tick:
                seg = s_
        return seg["ms"] + (tick - seg["tick"]) * 60_000.0 / (seg["bpm"] * tpb)
    return f


def midi_to_json(mid_path: Path, bpm: float, drum_segs: list[dict] | None = None) -> dict:
    """Reads STRUM's MIDI back into per-difficulty note lists in milliseconds (drums on the tempo
    segments they were quantised with, bass on the constant tempo STRUM wrote it with)."""
    import mido
    mid = mido.MidiFile(str(mid_path))
    ms_per_tick = 60_000.0 / (bpm * mid.ticks_per_beat)
    drum_ms = tick_to_ms_fn(drum_segs, mid.ticks_per_beat) if drum_segs else (lambda t: t * ms_per_tick)
    out = {}
    for track in mid.tracks:
        name = ""
        for m in track:
            if m.type == "track_name":
                name = m.name
                break
        if name != "PART DRUMS":
            continue
        abs_t = 0
        on = {}       # note → (tick, velocity)
        notes = []    # (start_tick, end_tick, note, vel)
        for m in track:
            abs_t += m.time
            if m.type == "note_on" and m.velocity > 0:
                on[m.note] = (abs_t, m.velocity)
            elif m.type in ("note_off", "note_on"):
                if m.note in on:
                    s, v = on.pop(m.note)
                    notes.append((s, abs_t, m.note, v))
        markers = [(s, e, TOM_MARKERS[n]) for s, e, n, _ in notes if n in TOM_MARKERS]
        to_ms = drum_ms if name == "PART DRUMS" else (lambda t: t * ms_per_tick)
        result = {}
        for diff, base in DIFFS.items():
            rows = []
            for s, e, n, v in notes:
                lane = n - base
                if 0 <= lane <= 4:
                    row = {"t": round(to_ms(s), 1), "len": round(max(0.0, to_ms(e) - to_ms(s)), 1), "lane": lane, "vel": v}
                    if name == "PART DRUMS":
                        row["tom"] = lane >= 2 and any(ms <= s < max(me, ms + 1) and ml == lane for ms, me, ml in markers)
                    else:
                        row["hopo"] = any(fs <= s < max(fe, fs + 1) for fs, fe, fn, _ in notes if fn == base + 5)
                        row["strum"] = any(fs <= s < max(fe, fs + 1) for fs, fe, fn, _ in notes if fn == base + 6)
                    rows.append(row)
            rows.sort(key=lambda r: (r["t"], r["lane"]))
            result[diff] = rows
        out[name] = result
    return out


DRUM_PADS_MAX = 2          # two hands; the kick is a foot


def drum_grid(beat: float) -> str:
    """Where a hit sits in its beat (same tolerance as the editor's DifficultyReducer)."""
    f = beat - math.floor(beat)
    if f <= 0.04 or f >= 0.96:
        return "beat"
    if abs(f - 0.5) <= 0.04:
        return "8th"
    if abs(f - 1 / 3) <= 0.04 or abs(f - 2 / 3) <= 0.04:
        return "trip"
    return "16th"


def reduce_drums(expert: list[dict], beat_of) -> dict:
    """
    Hard / Medium / Easy from the generated Expert with the editor's rules (DifficultyReducer.cs),
    not STRUM's own. Fed the real Expert of 60 official charts, STRUM's chain rebuilds their lower
    difficulties with F1 0.88 / 0.65 / 0.34 and these with 0.89 / 0.78 / 0.68: STRUM leaves Easy with
    kick and snare only, while official charts keep the hands (hi-hat, cymbals) and every pad's
    colour. Hard keeps beats, 8ths and triplets; Medium beats, triplets, anything a beat clear and
    the hit before a rest; Easy every beat, anything two beats clear and the hit before a rest. At
    most kick + two pads at once; on Easy a kick off the beat under a pad goes.
    """
    onsets: list[list] = []                       # [ms, beat, grid, rows]
    for r in sorted(expert, key=lambda r: (r["t"], r["lane"])):
        if onsets and r["t"] - onsets[-1][0] <= 10:
            if all(x["lane"] != r["lane"] for x in onsets[-1][3]):
                onsets[-1][3].append(r)
            continue
        b = beat_of(r["t"])
        onsets.append([r["t"], b, drum_grid(b), [r]])
    out = {"expert": expert}
    learned = learned_lower("drums", [{"t": t, "end": t + max(float(r.get("len", 0.0)) for r in rows),
                                       "lanes": sorted(r["lane"] for r in rows),
                                       "toms": [r["lane"] for r in rows if r.get("tom")]} for t, _b, _g, rows in onsets],
                            beat_of, LEARNED.get("ms_of"))
    for diff in ("hard", "medium", "easy"):
        kept: list[dict] = []
        if learned:
            for (_t, _b, _g, rows), chord in zip(onsets, learned[diff]):
                for lane in chord or []:
                    src = next((r for r in rows if r["lane"] == lane), rows[0])
                    row = dict(src)
                    row["lane"] = lane
                    if lane < 2:
                        row["tom"] = False
                    kept.append(row)
            out[diff] = kept
            continue
        last = -1e9
        for i, (_t, b, g, rows) in enumerate(onsets):
            gap = b - last + 0.01
            before_rest = i + 1 == len(onsets) or onsets[i + 1][1] - b >= 0.99
            if diff == "hard":
                ok = g in ("beat", "8th", "trip") or gap >= 0.5
            elif diff == "medium":
                ok = g in ("beat", "trip") or gap >= 1.0 or before_rest
            else:
                ok = g == "beat" or gap >= 2.0 or before_rest
            if not ok:
                continue
            last = b
            lanes = sorted(r["lane"] for r in rows)
            kick = 0 in lanes
            pads = [l for l in lanes if l != 0][:DRUM_PADS_MAX]
            if diff == "easy" and kick and pads and g != "beat":
                kick = False
            for lane in ([0] if kick else []) + pads:
                kept.append(dict(next(r for r in rows if r["lane"] == lane)))
        out[diff] = kept
    return out


def dump_arcade(work: Path, guitar: list[Ev], fills: dict, guitar_wav: Path, bars_ms, sections, song_end: float):
    """The arcade guitar's raw material (every stem's onsets before the merge + the song map), so who
    leads where can be tuned later without the models."""
    def ser(evs):
        return [{"t": e.t, "raw": e.raw, "lanes": e.lanes, "ring": e.ring, "pitches": list(e.pitches), "chord": e.chord,
                 "beat": e.beat, "grid": e.grid, "slide": list(e.slide) if e.slide else None} for e in evs]
    write_json(work / "arcade_input.json", {
        "guitar": {"wav": str(guitar_wav), "events": ser(guitar)},
        "fills": {k: {"wav": str(w), "events": ser(v)} for k, (v, w) in fills.items()},
        "bars": list(bars_ms or []), "sections": [s_.to_json() for s_ in (sections or [])], "song_end": song_end})


def fretformer_guitar(ours: dict, mix: list[Path], work: Path, beat_of, ms_of, bars_ms) -> dict | None:
    """Fretformer 2 writes the guitar; the arcade guitar (ours) fills what it leaves empty. None (and a
    warning) when it cannot run: the caller keeps our own guitar."""
    import fretformer
    from vocalai import AI_ROOT
    try:
        mix_wav = mix[0] if len(mix) == 1 and mix[0].suffix.lower() == ".wav" else work / "strum_mix.wav"
        if not mix_wav.exists():
            _mix_to_wav(mix, mix_wav)
        chart = fretformer.generate(mix_wav, AI_ROOT, progress)
        base = fretformer.read_chart(chart)
        if len(base) < 20:
            raise RuntimeError(f"solo {len(base)} notas")
        bars = bars_ms or [ms_of(b) for b in range(0, int(beat_of(max(r["t"] for r in base) + 8000)) + 5, 4)]
        merged, filled = fill_dead_stretches(base, ours["expert"], bars, bar_energy(mix_wav, bars))
        progress("guitar", 99, f"Guitarra: Fretformer 2 ({len(base)} notas) + guitarra arcade en {filled} compases que dejaba vacíos")
        return chart_from_expert(merged, "guitar", beat_of, ms_of)
    except Exception as e:  # noqa: BLE001
        emit(stage="warn", pct=0, msg=f"Fretformer no pudo hacer la guitarra ({e}); se usa el generador propio")
        return None


def guitar_rests(rows: list[dict], stems: dict, given: dict, mix: list[Path], work: Path, device: str,
                 bars_ms: list[float], ms_of, beat_of) -> list[dict]:
    """rest_with_guitar on the song's guitar (separated from the mix when it has no stem of its own);
    the rows as they came when that cannot be done."""
    try:
        stem = stems.get("guitar") or ensure_stem("guitar", given["guitar"], mix, work, device)
        bars = bars_ms or [ms_of(b) for b in range(0, int(beat_of(max(r["t"] for r in rows) + 8000)) + 5, 4)]
        kept, gone = rest_with_guitar(rows, bars, bar_energy(stem, bars))
    except Exception as e:  # noqa: BLE001
        emit(stage="warn", pct=0, msg=f"No se pudo comprobar dónde calla la guitarra ({e}); se dejan todas sus notas")
        return rows
    if gone:
        progress("guitar", 95, f"Guitarra: {gone} notas fuera, eran de otro instrumento mientras la guitarra calla")
    return kept


def run_fretformer3(parts: list[str], mix: list[Path], given: dict, work: Path) -> dict[str, list[dict]]:
    """Expert rows of the given parts from Fretformer 3 (fretformer.py), heard from the whole mix. A part
    it cannot make is left out with a warning: the caller falls back to the own model."""
    import fretformer
    from vocalai import AI_ROOT
    src = list(mix) or [p for k in ("drums", "bass", "guitar", "keys", "vocals") for p in given.get(k, [])]
    if not src:
        emit(stage="warn", pct=0, msg=f"Fretformer 3 necesita el audio de la canción; se usa el modelo propio")
        return {}
    try:
        mix_wav = src[0] if len(src) == 1 and Path(src[0]).suffix.lower() == ".wav" else work / "strum_mix.wav"
        if not mix_wav.exists():
            _mix_to_wav([Path(p) for p in src], mix_wav)
        res = fretformer.generate_parts(mix_wav, AI_ROOT, progress, parts)
    except Exception as e:  # noqa: BLE001
        emit(stage="warn", pct=0, msg=f"Fretformer 3 no pudo arrancar ({e}); se usa el modelo propio")
        return {}
    out = {}
    for part in parts:
        rows = res.get(part) or []
        if len(rows) >= 20:
            out[part] = rows
        else:
            why = res.get("errors", {}).get(part) or f"solo {len(rows)} notas"
            emit(stage="warn", pct=0, msg=f"Fretformer 3 no pudo hacer {KIND_ES[part]} ({why}); se usa el modelo propio")
    return out


def muscriptor_bass(args, mix: list[Path], given: dict, work: Path, device: str) -> list[dict] | None:
    """MuScriptor's bass notes from the full mix, before anything else takes the graphics card. None
    (and a warning) when it cannot run: the generator keeps its own bass."""
    import msbass
    from vocalai import AI_ROOT
    size = getattr(args, "bass_model", "medium") or "medium"
    try:
        src = mix or given.get("bass") or []
        if not src:
            raise RuntimeError("no hay audio de la canción")
        wav = src[0] if len(src) == 1 and src[0].suffix.lower() == ".wav" else work / "strum_mix.wav"
        if not wav.exists():
            _mix_to_wav(src, wav)
        return msbass.transcribe(wav, size, work, AI_ROOT, progress, device)
    except Exception as e:  # noqa: BLE001
        emit(stage="warn", pct=0, msg=f"MuScriptor no pudo escuchar el bajo ({e}); se usa el generador propio")
        return None


def run_charter(parts: list[str], mix: list[Path], stems: dict, given: dict, work: Path, beat_of, ms_of, sigs,
                device: str, raw: dict | None = None) -> dict[str, list[dict]]:
    """Expert rows of the given parts from the own charter model (charter_model.py), fed the mix and
    every stem there is (Demucs when the song has none). {} and a warning when it cannot run: the
    caller uses the previous engines."""
    import charter_model as CM
    why = CM.available()
    if why:
        emit(stage="warn", pct=0, msg=f"El modelo propio no está disponible ({why}); se usan los motores anteriores")
        return {}
    try:
        paths = {}
        for k in ("drums", "bass", "guitar", "keys", "other"):
            if k in stems:
                paths[k] = stems[k]
            elif given.get(k) or mix:
                try:
                    paths[k] = ensure_stem(k, given.get(k, []), mix, work, device)
                except Exception as e:  # noqa: BLE001 — one stem less, the model copes
                    emit(stage="warn", pct=0, msg=f"Modelo propio sin pista de {KIND_ES[k]}: {e}")
        if mix:
            mix_wav = mix[0] if len(mix) == 1 and mix[0].suffix.lower() == ".wav" else work / "strum_mix.wav"
            if not mix_wav.exists():
                _mix_to_wav(mix, mix_wav)
        else:
            mix_wav = _mix_to_wav(list(paths.values()), work / "charter_mix.wav")
        progress("charter", 0, f"Modelo propio: {', '.join(KIND_ES[p] for p in parts)}…")
        return CM.run(mix_wav, paths, beat_of, ms_of, sigs, parts, device, progress, raw)
    except Exception as e:  # noqa: BLE001
        import traceback
        traceback.print_exc(file=sys.stderr)
        emit(stage="warn", pct=0, msg=f"El modelo propio falló ({e}); se usan los motores anteriores")
        return {}


def fuse_rhythm(part: str, ff3: list[dict], charter: list[dict], raw: dict, work: Path) -> list[dict]:
    """Expert rows of the bass or the drums from both listeners (rhythm_fusion.py). Fretformer's own rows
    when our model has nothing to say or the song does not follow the chart's tempo map."""
    import rhythm_fusion as RF
    if not charter or part not in raw:
        return ff3
    write_json(work / f"rhythm_{part}.json", {"fretformer": ff3, "charter": charter})   # for tuning without the models
    ms, (P, A, thr) = raw["ms"], raw[part]
    if not RF.on_grid(ff3, ms):
        progress(part, 90, f"{KIND_ES[part].capitalize()}: la canción no sigue bien los pulsos del chart; notas solo de Fretformer 3")
        return ff3
    rows = RF.bass(ms, P, charter, ff3, thr) if part == "bass" else RF.drums(ms, P, A, ff3, thr)
    return rows if len(rows) >= 20 else ff3


def _pitch_at(t: float, starts, pitches: list[int], ends=None) -> int | None:
    """Pitch of the note starting within 70 ms of t, else of the one sounding there, else the last before."""
    import numpy as np
    if len(starts) == 0:
        return None
    k = int(np.argmin(np.abs(starts - t)))
    if abs(starts[k] - t) <= 70:
        return pitches[k]
    if ends is not None:
        on = np.nonzero((starts <= t + 30) & (ends > t + 30))[0]
        if len(on):
            return min(pitches[i] for i in on)
    i = int(np.searchsorted(starts, t)) - 1
    return pitches[i] if i >= 0 else pitches[0]


def charter_bass_events(rows: list[dict], own: list[Ev], ms_notes: list[dict] | None) -> tuple[list[Ev], str]:
    """The charter's bass onsets, each with the pitch heard there — MuScriptor's when given and it heard
    a bass of about the same size, else our detector's — so build_chart colours them by pitch. Bench
    (16 songs): onsets F1 0.87 vs 0.77 of our own onsets; colour 0.29 with MuScriptor, 0.22 with ours."""
    import numpy as np
    import msbass
    onsets = sorted({float(r["t"]) for r in rows})
    src = "propio"
    S = np.array([e.raw for e in own])
    P = [min(e.pitches) if e.pitches else 40 for e in own]
    E = None
    if ms_notes:
        ev = msbass.bass_events(ms_notes)
        if msbass.trusted(len(ev), len(onsets)):
            S = np.array([n["s"] for n in ms_notes])
            E = np.array([n["e"] for n in ms_notes])
            P = [n["p"] for n in ms_notes]
            src = "MuScriptor"
        else:
            emit(stage="warn", pct=0, msg=f"MuScriptor oyó {len(ev)} notas de bajo y el modelo propio {len(onsets)} ataques: "
                                          "demasiado distinto, los colores salen del tono del detector propio")
    order = np.argsort(S) if len(S) else []
    S = S[order] if len(S) else S
    P = [P[i] for i in order]
    if E is not None:
        E = E[order]
    out = []
    for i, t in enumerate(onsets):
        nxt = onsets[i + 1] if i + 1 < len(onsets) else t + 500
        p = _pitch_at(t, S, P, E)
        e = Ev(t, [], max(60.0, nxt - t - 20), [p if p is not None else 40])
        e.src = "charter"
        out.append(e)
    return out, src


def charter_guitar(rows: list[dict], mix: list[Path], work: Path, beat_of, ms_of) -> dict:
    """The charter's guitar onsets with Fretformer's chords where it plays within 80 ms (it hears the
    guitar's shapes better), the charter's own colours elsewhere or when Fretformer cannot run. Bench
    (8 songs): onsets F1 0.70 (Fretformer 0.65, Fretformer + arcade 0.60), 3.1 notes/s (official 2.6)."""
    import numpy as np
    chords: dict[float, list[dict]] = {}
    for r in rows:
        chords.setdefault(r["t"], []).append(r)
    ff = []
    if mix:
        import fretformer
        from vocalai import AI_ROOT
        try:
            mix_wav = mix[0] if len(mix) == 1 and mix[0].suffix.lower() == ".wav" else work / "strum_mix.wav"
            if not mix_wav.exists():
                _mix_to_wav(mix, mix_wav)
            ff = fretformer.read_chart(fretformer.generate(mix_wav, AI_ROOT, progress))
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"Fretformer no pudo dar los colores de la guitarra ({e}); se usan los del modelo propio")
    ff_t: list[float] = []
    ff_l: list[list[int]] = []
    for r in sorted(ff, key=lambda r: (r["t"], r["lane"])):
        if ff_t and r["t"] - ff_t[-1] <= 10:
            if r["lane"] <= 4 and r["lane"] not in ff_l[-1]:
                ff_l[-1].append(r["lane"])
            continue
        ff_t.append(r["t"])
        ff_l.append([r["lane"]] if r["lane"] <= 4 else [])
    fs = np.array(ff_t)
    merged, took = [], 0
    for t, rs in sorted(chords.items()):
        lanes = sorted(r["lane"] for r in rs)
        if len(fs):
            k = int(np.argmin(np.abs(fs - t)))
            if abs(fs[k] - t) <= 80 and ff_l[k]:
                lanes = sorted(ff_l[k])
                took += 1
        for l in lanes:
            merged.append({"t": t, "len": rs[0]["len"], "lane": l, "hopo": False, "src": "charter"})
    how = f", colores de Fretformer en el {100 * took // max(1, len(chords))} %" if ff else ""
    progress("guitar", 99, f"Guitarra: modelo propio, {len(chords)} ataques{how}")
    return chart_from_expert(merged, "guitar", beat_of, ms_of)


def muscriptor_events(ours: list[Ev], ms_notes: list[dict]) -> list[Ev] | None:
    """MuScriptor's bass as our onsets (lowest of notes starting together, its own lengths) — or None
    when it heard far fewer or far more notes than our detector: then it misheard the bass."""
    import msbass
    rows = msbass.bass_events(ms_notes)
    if not msbass.trusted(len(rows), len(ours)):
        emit(stage="warn", pct=0, msg=f"MuScriptor oyó {len(rows)} notas de bajo y el detector propio {len(ours)}: "
                                      "demasiado distinto para fiarse, se usa el generador propio")
        return None
    out = []
    for r in rows:
        e = Ev(r["t"], [], r["ring"], [r["pitch"]])
        e.src = "muscriptor"
        out.append(e)
    return out


def cmd_ms_status(args):
    """What MuScriptor needs before it can chart a bass: its code, a Hugging Face account that accepted
    the licence, the weights (medium / large)."""
    import msbass
    from vocalai import AI_ROOT
    emit(done=True, **msbass.status(AI_ROOT))


def cmd_ms_login(args):
    """Saves a Hugging Face token (read from stdin, never from the command line) for MuScriptor."""
    import msbass
    tok = sys.stdin.readline().strip()
    if not tok:
        fail("No se recibió ningún token")
    try:
        name = msbass.login(tok)
    except Exception as e:  # noqa: BLE001
        fail(f"Hugging Face no aceptó el token ({type(e).__name__})")
    emit(done=True, user=name, access={s: msbass.access(s) for s in msbass.SIZES})


def cmd_sections(args):
    """
    The song map on its own: bars → sections, straight from the mix. No models, no GPU, nothing to
    download — the editor calls this to fill in a chart's practice sections and to let the user correct
    them before generating any instrument.
    """
    import soundfile as sf
    work = Path(args.workdir).resolve()
    work.mkdir(parents=True, exist_ok=True)
    t0 = time.time()
    mix = [Path(p_).resolve() for p_ in (args.mix or []) if Path(p_).exists()]
    if not mix:
        fail("No hay audio de la canción para leer el mapa")
    segs = load_tempo(args.tempo)
    bpm = segs[0]["bpm"] if segs else (float(args.bpm) if args.bpm and args.bpm > 0 else 120.0)
    beat_of, ms_of = beat_fns(args.tempo, bpm)
    progress("sections", 5, "Preparando el audio de la canción…")
    wav = structure_mix(work, mix, {})
    if wav is None:
        fail("No se pudo preparar el audio de la canción")
    end = 0.0
    for p_ in mix:
        try:
            end = max(end, sf.info(str(p_)).duration * 1000.0)
        except Exception:  # noqa: BLE001
            pass
    bars = structure.bar_lines(beat_of, ms_of, end or 300_000.0, load_signatures(args.tempo))
    progress("sections", 35, f"{len(bars) - 1} compases; buscando las partes de la canción…")
    lead = Path(args.lead).resolve() if getattr(args, "lead", None) and Path(args.lead).exists() else None
    secs = structure.analyze(wav, bars, vocal_spans=load_vocal_spans(args.tempo) or None, lead_wav=lead)
    out = Path(args.out).resolve() if args.out else work / "sections.json"
    write_json(out, {"sections": [s_.to_json() for s_ in secs], "bars": len(bars) - 1})
    progress("sections", 100, f"Mapa de la canción: {structure.map_text(secs)}" if secs
                              else "No se pudieron distinguir las partes de la canción")
    emit(done=True, out=str(out), seconds=round(time.time() - t0, 1), count=len(secs))


def cmd_run(args):
    global SLIDES, STEM6_ENGINE
    SLIDES = bool(getattr(args, "slides", False))
    if getattr(args, "stem6", None):
        STEM6_ENGINE = args.stem6
    work = Path(args.workdir).resolve()      # absolute: STRUM is driven from its own folder (chdir)
    # every other path too: read after the chdir, a relative tempo map is silently not found and the
    # parts are built on a constant tempo
    for name in ("out", "tempo", "sections"):
        if getattr(args, name, None):
            setattr(args, name, str(Path(getattr(args, name)).resolve()))
    for name in ("mix", "drums_audio", "bass_audio", "guitar_audio", "keys_audio"):
        v = getattr(args, name, None)
        if isinstance(v, list):
            setattr(args, name, [str(Path(x).resolve()) for x in v])
        elif v:
            setattr(args, name, str(Path(v).resolve()))
    work.mkdir(parents=True, exist_ok=True)
    t0 = time.time()
    device = pick_device(args.device)
    strum = Path(args.strum_dir).resolve()
    if not source_ok(strum) or missing_checkpoints(strum):
        fail("Faltan el código o los modelos de STRUM: descárgalos primero")
    mix = [Path(p).resolve() for p in (args.mix or [])]
    want = {"drums": bool(args.drums), "bass": bool(args.bass), "guitar": bool(args.guitar), "keys": bool(args.keys)}
    given = {k: [Path(p).resolve() for p in (v or [])] for k, v in
             (("drums", args.drums_audio), ("bass", args.bass_audio), ("guitar", args.guitar_audio), ("keys", args.keys_audio))}
    if not any(want.values()):
        fail("Nada que generar (--drums / --bass / --guitar / --keys)")

    # MuScriptor listens to the whole mix and needs the whole graphics card (large: ≈ 8 GB): before
    # Demucs and STRUM load anything
    # Fretformer 3 (Autochart) first, while the graphics card is free: the parts that use it
    bass_engine = getattr(args, "bass_engine", "ours")
    drums_engine = getattr(args, "drums_engine", "strum")
    guitar_engine = getattr(args, "guitar_engine", "ours")
    # «fusion»: Fretformer 3 and our model together; each alone when the other cannot run
    fused_parts = [p for p, e in (("drums", drums_engine), ("bass", bass_engine)) if want[p] and e == "fusion"]
    if guitar_engine == "fretformer":                 # Fretformer 2 + arcade is gone: its successor
        guitar_engine = args.guitar_engine = "fretformer3"
    ff3_parts = [p for p, on in (("guitar", want["guitar"] and guitar_engine == "fretformer3"),
                                 ("drums", want["drums"] and drums_engine in ("fretformer3", "fusion")),
                                 ("bass", want["bass"] and bass_engine in ("fretformer3", "fusion"))) if on]
    ff3_rows = run_fretformer3(ff3_parts, mix, given, work) if ff3_parts else {}
    ff3_failed = [p for p in ff3_parts if p not in ff3_rows]

    ms_bass = None
    if want["bass"] and (bass_engine == "muscriptor" or (bass_engine == "charter" and getattr(args, "bass_colour", "own") == "muscriptor")):
        ms_bass = muscriptor_bass(args, mix, given, work, device)

    # a part Fretformer 3 already made needs no stem of its own (its guitar fill neither)
    stems = {k: ensure_stem(k, given[k], mix, work, device) for k in want if want[k] and (k not in ff3_rows or k in fused_parts)}
    # Guitar Hero style: the guitar part also plays whatever else carries the tune when the guitar is
    # quiet — the keys stem when no keys part is made, and the "other" instruments (brass, strings,
    # accordion, charango…) when the mix was separated
    fill_kinds = []
    if want["guitar"] and getattr(args, "guitar_fill", True) and "guitar" not in ff3_rows:
        if not want["keys"]:
            if given["keys"] or (mix and not given["guitar"]):
                fill_kinds.append("keys")
        if mix and not given["guitar"]:
            fill_kinds.append("other")
        for k in fill_kinds:
            try:
                stems[k] = ensure_stem(k, given.get(k, []), mix, work, device)
            except SystemExit:
                raise
            except Exception as e:  # noqa: BLE001
                emit(stage="warn", pct=0, msg=f"Sin pista de {KIND_ES[k]} para rellenar la guitarra: {e}")
        fill_kinds = [k for k in fill_kinds if k in stems]

    segs = load_tempo(args.tempo)
    bpm = segs[0]["bpm"] if segs else (float(args.bpm) if args.bpm and args.bpm > 0 else 120.0)
    beat_of, ms_of = beat_fns(args.tempo, bpm)
    sigs = load_signatures(args.tempo)
    LEARNED.update(on=not getattr(args, "rules_reducer", False), sigs=sigs, ms_of=ms_of)

    # the own charter model (trained on the official charts): where the notes go for drums, bass and
    # guitar when chosen; before STRUM loads its models, so the graphics card is free for MERT
    # (and for the parts Fretformer 3 could not make)
    charter_parts = [p for p, on in (("drums", want["drums"] and (drums_engine in ("charter", "fusion") or "drums" in ff3_failed)),
                                     ("bass", want["bass"] and (bass_engine in ("charter", "fusion") or "bass" in ff3_failed)),
                                     ("guitar", want["guitar"] and (guitar_engine == "charter" or "guitar" in ff3_failed))) if on]
    charter_raw: dict = {}
    charter_rows = run_charter(charter_parts, mix, stems, given, work, beat_of, ms_of, sigs, device, charter_raw) if charter_parts else {}
    for p in fused_parts:
        if p in ff3_rows:
            ff3_rows[p] = fuse_rhythm(p, ff3_rows[p], charter_rows.pop(p, []), charter_raw, work)

    bp = load_strum(strum)
    bridge = _LogBridge()
    logging.getLogger().addHandler(bridge)
    logging.getLogger().setLevel(logging.INFO)
    strum_drums = want["drums"] and not charter_rows.get("drums") and "drums" not in ff3_rows
    pipeline = bp.BatchPipeline(output_dir=work / "strum_out", include_drums=strum_drums, include_guitar=False,
                                include_bass=False, include_vocals=False, include_keys=False, device=device)
    if segs:
        # STRUM builds one constant tempo event inside transcribe_drums; hand it the chart's real
        # tempo segments instead so its quantiser snaps every region to the right grid.
        import importlib
        from src.preprocessing.parsers.midi_parser import TempoEvent
        bih = importlib.import_module("batch_infer_hybrid")
        real_events = [TempoEvent(tick=s_["tick"], tempo_bpm=s_["bpm"], time_ms=s_["ms"]) for s_ in segs]
        _orig_build_chart = bih.build_chart

        def _build_chart_with_tempo(*a, **kw):
            if "tempo_events" in kw:
                kw["tempo_events"] = list(real_events)
            return _orig_build_chart(*a, **kw)
        bih.build_chart = _build_chart_with_tempo
        progress("drums" if want["drums"] else "bass", 0, f"Rejilla del chart: {len(segs)} tramo(s) de tempo, {bpm:.1f} BPM al inicio")

    data = {"version": VERSION, "bpm": bpm, "device": device, "strum_sha": STRUM_SHA,
            "drums": None, "bass": None, "guitar": None, "keys": None, "sections": [],
            "sources": {k: ("song" if given[k] else "demucs") for k in want if want[k]}}

    # the song map: bars → sections. Everything that follows (riffs, colours per section, who leads
    # the arcade guitar) hangs off it, so it is read once, before any part is built.
    bars_ms: list[float] = []
    sections: list = []
    if getattr(args, "structure", True):
        try:
            import soundfile as sf_
            audio_end = 0.0
            for pth in list(stems.values()) + [Path(x) for x in mix]:
                try:
                    audio_end = max(audio_end, sf_.info(str(pth)).duration * 1000.0)
                except Exception:  # noqa: BLE001  (not every path is readable audio)
                    pass
            bars_ms = structure.bar_lines(beat_of, ms_of, audio_end or 300_000.0, sigs)
            sections = song_map(work, mix, stems, bars_ms, args.tempo, getattr(args, "sections", None))
            data["sections"] = [s_.to_json() for s_ in sections]
        except Exception as e:  # noqa: BLE001
            emit(stage="warn", pct=0, msg=f"No se pudo leer el mapa de la canción ({e}); se genera sin él")
            bars_ms, sections = [], []

    if want["drums"] and ff3_rows.get("drums"):
        drums = reduce_drums(ff3_rows["drums"], beat_of)
        progress("drums", 100, f"Batería ({'Fretformer 3 + modelo propio' if 'drums' in fused_parts else 'Fretformer 3'}): {len(drums['expert'])} golpes en Expert; Hard / Medium / Easy "
                               f"{len(drums['hard'])} / {len(drums['medium'])} / {len(drums['easy'])}")
        data["drums"] = drums
    elif want["drums"] and charter_rows.get("drums"):
        drums = reduce_drums(charter_rows["drums"], beat_of)
        how = ("con el modelo aprendido de los charts oficiales" if "drums" in LEARNED.get("used", ())
               else "con las reglas de los charts oficiales")
        progress("drums", 100, f"Batería (modelo propio): {len(drums['expert'])} golpes en Expert; Hard / Medium / Easy "
                               f"{len(drums['hard'])} / {len(drums['medium'])} / {len(drums['easy'])}, {how}")
        data["drums"] = drums
    elif want["drums"]:
        bridge.set("drums", 0, 95)
        progress("drums", 0, "Cargando los modelos de batería…")
        drums_chart = pipeline.transcribe_drums(stems["drums"], bpm, song_folder=None, phase_offset_ms=0.0)
        if drums_chart is None:
            emit(stage="warn", pct=0, msg="La transcripción de batería falló (mira el registro)")
        else:
            progress("drums", 100, f"Batería: {len(drums_chart.hits)} golpes")
            mid_path = work / "strum.mid"
            pipeline.create_combined_midi(mid_path, bpm, drums_chart=drums_chart)
            drums = midi_to_json(mid_path, bpm, drum_segs=segs or None).get("PART DRUMS")
            if drums and drums.get("expert"):
                drums = reduce_drums(drums["expert"], beat_of)
                how = ("con el modelo aprendido de los charts oficiales" if "drums" in LEARNED.get("used", ())
                       else "con las reglas de los charts oficiales")
                progress("drums", 100, f"Batería: Hard / Medium / Easy {len(drums['hard'])} / {len(drums['medium'])} / "
                                       f"{len(drums['easy'])} golpes, {how}")
            data["drums"] = drums

    raw_parts: dict[str, list[Ev]] = {}      # onsets before the chart is built (the arcade guitar can borrow them)
    for kind in ("bass", "guitar", "keys"):
        if not want[kind]:
            continue
        bridge.set(kind, 0, 90)
        if ff3_rows.get(kind):
            try:
                rows = ff3_rows[kind]
                # one guitar for the whole band («arcade») may play the keyboard's tune when nobody else has it
                if kind == "guitar" and (want["keys"] or not getattr(args, "guitar_fill", True)):
                    rows = guitar_rests(rows, stems, given, mix, work, device, bars_ms, ms_of, beat_of)
                data[kind] = chart_from_expert(rows, kind, beat_of, ms_of)
                progress(kind, 100, f"{KIND_ES[kind].capitalize()} ({'Fretformer 3 + modelo propio' if kind in fused_parts else 'Fretformer 3'}): {len(data[kind]['expert'])} notas en Expert")
                continue
            except Exception as e:  # noqa: BLE001
                emit(stage="warn", pct=0, msg=f"No se pudo montar {KIND_ES[kind]} de Fretformer 3 ({e}); se usa el generador anterior")
        if kind == "guitar" and charter_rows.get("guitar"):
            try:
                # when Fretformer 3 already failed, the own model's colours (no second try)
                data[kind] = charter_guitar(charter_rows["guitar"], [] if "guitar" in ff3_failed else mix, work, beat_of, ms_of)
                progress(kind, 100, f"Guitarra: {len(data[kind]['expert'])} notas en Expert")
                continue
            except Exception as e:  # noqa: BLE001
                emit(stage="warn", pct=0, msg=f"La guitarra del modelo propio falló ({e}); se usa el generador anterior")
        progress(kind, 0, f"Transcribiendo {KIND_ES[kind]}…")
        try:
            if kind == "keys":
                evs, pn = keys_events(stems[kind], device)
            else:
                evs, pn = strum_events(stems[kind], bpm, device, is_bass=kind == "bass")
                place_on_grid(evs, beat_of, ms_of)          # the grid position decides chords vs melody
                bp_ring_and_pitch(evs, pn, kind)
                if kind == "bass":
                    try:
                        changed = crepe_bass_pitch(evs, stems[kind], device)
                        progress(kind, 60, f"Bajo: tono por CREPE en {changed} ataques")
                    except Exception as e:  # noqa: BLE001
                        emit(stage="warn", pct=0, msg=f"CREPE no pudo afinar el bajo ({e}); se usa Basic Pitch")
                    raw_parts["bass"] = [e.clone() for e in evs]
                    if charter_rows.get("bass"):
                        own_n = len(evs)
                        evs, colour_src = charter_bass_events(charter_rows["bass"], raw_parts["bass"], ms_bass)
                        progress(kind, 70, f"Bajo: {len(evs)} ataques del modelo propio (el detector oyó {own_n}), "
                                           f"colores por el tono {'de MuScriptor' if colour_src == 'MuScriptor' else 'del detector propio'}")
                    elif ms_bass is not None and bass_engine == "muscriptor":
                        swapped = muscriptor_events(evs, ms_bass)
                        if swapped:
                            progress(kind, 70, f"Bajo: {len(swapped)} notas de MuScriptor (el detector propio oyó {len(evs)})")
                            evs = swapped
            if kind == "guitar" and fill_kinds:
                fills = {}
                for fk in fill_kinds:
                    try:
                        if fk == "keys":
                            fevs, fpn = keys_events(stems[fk], device)
                            for fe in fevs:
                                fe.pitches = (max(fe.pitches),) if fe.pitches else ()
                        else:
                            fevs, fpn = strum_events(stems[fk], bpm, device, is_bass=False, kind="other")
                            place_on_grid(fevs, beat_of, ms_of)
                            bp_ring_and_pitch(fevs, fpn, "guitar")
                        ring_from_audio(fevs, stems[fk])
                        fills[fk] = (fevs, stems[fk])
                        pn = list(pn) + list(fpn)
                    except Exception as e:  # noqa: BLE001
                        emit(stage="warn", pct=0, msg=f"No se pudo transcribir {KIND_ES[fk]} para la guitarra: {e}")
                if "bass" in raw_parts and stems.get("bass"):
                    bevs = [e.clone() for e in raw_parts["bass"]]
                    ring_from_audio(bevs, stems["bass"])
                    fills["bass"] = (bevs, stems["bass"])
                song_end = max([e.raw for e in evs] + [fe.raw for f in fills.values() for fe in f[0]] + [0.0]) + 2000
                try:
                    dump_arcade(work, evs, fills, stems["guitar"], bars_ms, sections, song_end)
                except Exception as e:  # noqa: BLE001
                    emit(stage="warn", pct=0, msg=f"No se pudo guardar el material de la guitarra arcade: {e}")
                evs = arcade_merge(evs, fills, stems["guitar"], beat_of, ms_of, song_end,
                                   bars_ms=bars_ms or None, sections=sections or None)
            if not evs:
                emit(stage="warn", pct=0, msg=f"No se detectó nada en la pista de {KIND_ES[kind]}")
                continue
            progress(kind, 92, f"{KIND_ES[kind].capitalize()}: {len(evs)} ataques, {len(pn)} notas de Basic Pitch; construyendo el chart…")
            if kind == "bass" and evs[0].src in ("muscriptor", "charter"):
                pass                                  # MuScriptor / the charter give each note its own length
            elif not (kind == "guitar" and fill_kinds):
                ring_from_audio(evs, stems[kind])
            else:
                ring_from_audio([e for e in evs if e.src == "guitar"], stems[kind])
            write_json(work / f"events_{kind}.json", {   # the raw material, for tuning without the models
                "events": [{"t": e.raw, "lanes": e.lanes, "ring": e.ring, "pitches": list(e.pitches), "chord": e.chord, "src": e.src,
                            "slide": list(e.slide) if e.slide else None} for e in evs],
                "bp": [{"s": round(getattr(p, "t_start", getattr(p, "start_time", 0.0)), 4), "e": round(getattr(p, "t_end", getattr(p, "end_time", 0.0)), 4),
                        "m": int(getattr(p, "midi", getattr(p, "midi_pitch", 0))), "a": round(float(getattr(p, "amplitude", 1.0)), 3)} for p in pn]})
            data[kind] = build_chart(evs, kind, beat_of, ms_of, pn=pn, sections=sections or None,
                                     bars_ms=bars_ms or None)
            if kind == "guitar" and getattr(args, "guitar_engine", "ours") == "fretformer" and mix:
                data[kind] = fretformer_guitar(data[kind], mix, work, beat_of, ms_of, bars_ms) or data[kind]
            x = data[kind]["expert"]
            progress(kind, 100, f"{KIND_ES[kind].capitalize()}: {len(x)} notas en Expert")
        except Exception as e:  # noqa: BLE001
            import traceback
            traceback.print_exc(file=sys.stderr)
            emit(stage="warn", pct=0, msg=f"La transcripción de {KIND_ES[kind]} falló: {e}")

    if all(data[k] is None for k in ("drums", "bass", "guitar", "keys")):
        fail("No se pudo generar ninguna pista")
    out = Path(args.out).resolve() if args.out else work / "chartai.json"
    data["stats"] = {k: {d: len(v) for d, v in (data[k] or {}).items()} for k in ("drums", "bass", "guitar", "keys")}
    write_json(out, data)
    emit(done=True, out=str(out), seconds=round(time.time() - t0, 1), device=device, stats=data["stats"])


# ── main ─────────────────────────────────────────────────────────────────

def main(argv=None):
    ap = argparse.ArgumentParser(prog="chartai")
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("check")
    p.add_argument("--strum-dir", required=True)
    p = sub.add_parser("install")
    p.add_argument("--strum-dir", required=True)
    p = sub.add_parser("ms-status")
    p = sub.add_parser("ms-login")
    p = sub.add_parser("sections")
    p.add_argument("--workdir", required=True)
    p.add_argument("--out", default=None)
    p.add_argument("--bpm", type=float, default=120.0)
    p.add_argument("--tempo", default=None, help="json {ticks_per_beat, events, signatures, vocals} of the chart")
    p.add_argument("--mix", action="append", help="every stem of the song (or song.ogg)")
    p.add_argument("--lead", default=None, help="the guitar stem, to tell a solo from a bridge")
    p = sub.add_parser("run")
    p.add_argument("--strum-dir", required=True)
    p.add_argument("--workdir", required=True)
    p.add_argument("--out", default=None)
    p.add_argument("--bpm", type=float, default=120.0)
    p.add_argument("--tempo", default=None, help="json {ticks_per_beat, events:[{tick,bpm,ms}]} of the chart")
    p.add_argument("--drums", action="store_true")
    p.add_argument("--bass", action="store_true")
    p.add_argument("--guitar", action="store_true")
    p.add_argument("--keys", action="store_true")
    p.add_argument("--slides", action="store_true", help="chart slides as HOPO chains through the lanes in between (bass and guitar)")
    p.add_argument("--drums-engine", choices=["strum", "charter", "fretformer3", "fusion"], default="strum",
                   help="fusion: Fretformer 3 and the own model together (rhythm_fusion.py); charter: the own model trained on official charts writes the drums (bench F1 0.95 vs STRUM 0.69); "
                        "fretformer3: Fretformer 3 (Autochart; bench exact pads 0.82 vs 0.76 of the own model)")
    p.add_argument("--bass-colour", choices=["own", "muscriptor"], default="own",
                   help="with --bass-engine charter: whose pitch colours the charter's onsets (muscriptor uses --bass-model)")
    p.add_argument("--guitar-engine", choices=["ours", "fretformer", "charter", "fretformer3"], default="ours",
                   help="fretformer3: Fretformer 3 (Autochart, downloaded on first use; non-commercial weights) writes the guitar "
                        "(bench exact chords 0.33 vs 0.14); charter: the own model's onsets with Fretformer 3's chords; "
                        "fretformer: same as fretformer3 (kept for old settings)")
    p.add_argument("--bass-engine", choices=["ours", "muscriptor", "charter", "fretformer3", "fusion"], default="ours",
                   help="fusion: Fretformer 3 and the own model together (rhythm_fusion.py); muscriptor: MuScriptor (Kyutai x Mirelo; source and gated weights downloaded on first use, non-commercial weights) hears the bass notes in the full mix")
    p.add_argument("--bass-model", choices=["medium", "large"], default="medium", help="MuScriptor size (large: ≈ 8 GB of graphics memory)")
    p.add_argument("--rules-reducer", action="store_true",
                   help="Hard / Medium / Easy with the hand-written rules instead of the model learned from official charts")
    p.add_argument("--stem6", choices=["demucs", "roformer"], default=None, help="guitar / keys / other separation: htdemucs_6s or BS-RoFormer SW")
    p.add_argument("--no-structure", dest="structure", action="store_false", help="no song map: no riff templates, no colours per section, the arcade guitar switches per bar")
    p.add_argument("--sections", default=None, help="json {sections:[…]} with the map the user corrected in the editor")
    p.add_argument("--no-guitar-fill", dest="guitar_fill", action="store_false", help="guitar only from the guitar stem (no keys / other instruments when it is quiet)")
    p.add_argument("--drums-audio", action="append")
    p.add_argument("--bass-audio", action="append")
    p.add_argument("--guitar-audio", action="append")
    p.add_argument("--keys-audio", action="append")
    p.add_argument("--mix", action="append")
    p.add_argument("--device", default="auto")
    args = ap.parse_args(argv)
    try:
        {"check": cmd_check, "install": cmd_install, "run": cmd_run, "sections": cmd_sections,
         "ms-status": cmd_ms_status, "ms-login": cmd_ms_login}[args.cmd](args)
    except SystemExit:
        raise
    except Exception as e:  # noqa: BLE001
        import traceback
        traceback.print_exc(file=sys.stderr)
        fail(f"{type(e).__name__}: {e}")


if __name__ == "__main__":
    main()
