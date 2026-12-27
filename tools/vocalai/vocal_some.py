"""
SOME (Singing-Oriented MIDI Extractor, openvpi, MIT) for the vocal generator: the notes the singer
sings, read from the stem alone. The lyrics pipeline keeps deciding WHICH syllable goes WHEN; SOME
decides the PITCH of each one and where a held syllable moves to another note (a melisma: the
syllable keeps its text and the extra notes are "+").

Measured on the bench (tools/bench/vocals.py, 7 songs with their own vocal stems, official PART
VOCALS as reference): SOME alone follows the official melody 71 % of the sung time against 62 % for
CREPE per syllable.
"""
from __future__ import annotations

import shutil
import sys
import types
import urllib.request
import zipfile
from pathlib import Path, PurePosixPath

import verify

ENGINE_DIR = Path(__file__).resolve().parent / "some_engine"     # openvpi/SOME inference code (MIT)
WEIGHTS_URL = "https://github.com/openvpi/SOME/releases/download/v1.0.0-baseline/0119_continuous128_5spk.zip"

MIN_PART = 0.06      # s: a melisma part shorter than this is not a note of its own
SNAP = 0.10          # s: a syllable edge this close to where SOME hears a note start / end moves there


def _overlap(a0: float, a1: float, b0: float, b1: float) -> float:
    return max(0.0, min(a1, b1) - max(a0, b0))


def _pitch_of(parts: list[tuple[float, float]]) -> int:
    """Duration-weighted median of (midi, weight)."""
    parts = sorted(parts)
    total = sum(w for _, w in parts)
    acc = 0.0
    for m, w in parts:
        acc += w
        if acc >= total / 2:
            return int(round(m))
    return int(round(parts[-1][0]))


def snap_to_some(notes: list[dict], some: list[dict]) -> list[dict]:
    """Syllable edges moved to SOME's note edges when they are within SNAP (the aligner reads text,
    SOME hears the voice start and stop), never across the neighbouring syllables."""
    import bisect
    s_starts = sorted(x["start"] for x in some)
    s_ends = sorted(x["end"] for x in some)
    out = [dict(n) for n in notes]

    def nearest(arr, t):
        i = bisect.bisect_left(arr, t)
        best = None
        for j in (i - 1, i):
            if 0 <= j < len(arr) and abs(arr[j] - t) <= SNAP and (best is None or abs(arr[j] - t) < abs(best - t)):
                best = arr[j]
        return best

    for k, n in enumerate(out):
        lo = out[k - 1]["end"] if k else 0.0
        hi = out[k + 1]["start"] if k + 1 < len(out) else 1e9
        s0 = nearest(s_starts, n["start"])
        if s0 is not None and lo <= s0 < n["end"] - MIN_PART:
            n["start"] = round(s0, 3)
        e0 = nearest(s_ends, n["end"])
        if e0 is not None and n["start"] + MIN_PART < e0 <= hi:
            n["end"] = round(e0, 3)
    return out


def refine_with_some(notes: list[dict], some: list[dict], split: bool = True) -> list[dict]:
    """
    notes: the syllable notes ({start, end, midi, text, …} in seconds); some: SOME's notes
    ({start, end, midi}). Returns new notes: pitch from SOME where it heard the voice, and with
    split=True a syllable that SOME hears as several pitches becomes the syllable + "+" notes.
    """
    some = sorted(some, key=lambda x: x["start"])
    starts = [s["start"] for s in some]
    import bisect
    out: list[dict] = []
    for n in notes:
        a, b = float(n["start"]), float(n["end"])
        i = max(0, bisect.bisect_left(starts, a - 10.0))
        hits = []
        while i < len(some) and some[i]["start"] < b:
            o = _overlap(a, b, some[i]["start"], some[i]["end"])
            if o > 0:
                hits.append((some[i], o))
            i += 1
        if not hits:
            out.append(dict(n))
            continue
        if not split or len(hits) == 1 or str(n.get("text", "")).strip() in ("", "+"):
            m = dict(n)
            m["midi"] = _pitch_of([(h["midi"], o) for h, o in hits])
            out.append(m)
            continue
        # cut the syllable where SOME starts a new note, then merge neighbours with the same pitch
        cuts = [a] + [h["start"] for h, _ in hits[1:] if a + MIN_PART < h["start"] < b - MIN_PART] + [b]
        segs = []
        for s0, s1 in zip(cuts, cuts[1:]):
            here = [(h["midi"], _overlap(s0, s1, h["start"], h["end"])) for h, _ in hits]
            here = [(m_, w) for m_, w in here if w > 0]
            pitch = _pitch_of(here) if here else (segs[-1][2] if segs else int(n["midi"]))
            if segs and segs[-1][2] == pitch:
                segs[-1] = (segs[-1][0], s1, pitch)
            else:
                segs.append((s0, s1, pitch))
        for k, (s0, s1, pitch) in enumerate(segs):
            m = dict(n)
            m["start"], m["end"], m["midi"] = round(s0, 3), round(s1, 3), pitch
            if k:
                m["text"] = "+"
            out.append(m)
    return out


# ── running SOME ─────────────────────────────────────────────────────────

def ensure_weights(folder: Path) -> Path:
    """The SOME checkpoint (+ its config.yaml) in folder, downloaded the first time (≈ 350 MB zip)."""
    folder.mkdir(parents=True, exist_ok=True)
    found = list(folder.rglob("*.ckpt"))
    if found:
        return found[0]
    tmp = folder / "some.zip.part"
    urllib.request.urlretrieve(WEIGHTS_URL, tmp)
    with zipfile.ZipFile(tmp) as z:
        ckpt = PurePosixPath(next(n for n in z.namelist() if n.endswith(".ckpt")))
        out = folder / ckpt.parent.name
        out.mkdir(exist_ok=True)
        parts = []
        for member, key in ((ckpt.with_name("config.yaml"), "some/config.yaml"), (ckpt, "some/model.ckpt")):
            part = out / (member.name + ".part")
            with z.open(str(member)) as src, open(part, "wb") as dst:
                shutil.copyfileobj(src, dst)
            parts.append((part, out / member.name, verify.SHA256[key]))
    tmp.unlink(missing_ok=True)
    for part, _, sha256 in parts:
        verify.check(part, sha256)
    for part, final, _ in parts:
        part.replace(final)
    return out / ckpt.name


def _stub(name: str, **attrs):
    mod = types.ModuleType(name)
    for k, v in attrs.items():
        setattr(mod, k, v)
    sys.modules[name] = mod


def load_model(ckpt: Path, device: str):
    """SOME's inference class; its training-only imports (lightning, parselmouth) are stubbed."""
    import importlib
    import yaml
    if "lightning" not in sys.modules:
        class _Any:
            def __init__(self, *a, **k):
                pass
        _stub("lightning.pytorch", LightningModule=_Any, Callback=_Any)
        _stub("lightning", pytorch=sys.modules["lightning.pytorch"])
        _stub("lightning.pytorch.callbacks", ModelCheckpoint=_Any, TQDMProgressBar=_Any)
        _stub("lightning.pytorch.utilities")
        _stub("lightning.pytorch.utilities.rank_zero", rank_zero_info=print, rank_zero_only=lambda f: f)
    if "parselmouth" not in sys.modules:
        _stub("parselmouth")
    if str(ENGINE_DIR) not in sys.path:
        sys.path.insert(0, str(ENGINE_DIR))
    import inference
    config = yaml.safe_load((ckpt.parent / "config.yaml").read_text(encoding="utf-8"))
    pkg, name = inference.task_inference_mapping[config["task_cls"]].rsplit(".", 1)
    cls = getattr(importlib.import_module(pkg), name)
    return cls(config=config, model_path=ckpt, device=device), config


def transcribe(wav: Path, weights_dir: Path, device: str) -> list[dict]:
    """SOME's notes on a vocal stem: [{start, end, midi}] (seconds, MIDI as a float)."""
    import librosa
    import io as _io
    import contextlib
    model, config = load_model(ensure_weights(weights_dir), device)
    from utils.slicer2 import Slicer
    sr = config["audio_sample_rate"]
    y, _ = librosa.load(str(wav), sr=sr, mono=True)
    chunks = Slicer(sr=sr, max_sil_kept=1000).slice(y)
    with contextlib.redirect_stdout(_io.StringIO()):          # SOME prints its config and a progress bar
        outs = model.infer([c["waveform"] for c in chunks])
    notes = []
    for c, o in zip(chunks, outs):
        t = float(c["offset"])
        for midi, dur, rest in zip(o["note_midi"], o["note_dur"], o["note_rest"]):
            if not rest:
                notes.append({"start": round(t, 3), "end": round(t + float(dur), 3), "midi": round(float(midi), 2)})
            t += float(dur)
    return notes
