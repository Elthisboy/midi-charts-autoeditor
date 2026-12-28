"""
What the generators download on first use, for the editor's quick installer:

    vocalai.py models --check              what is on disk: {"done": true, "components": [{id, state, mb}]}
    vocalai.py models --install <id>       downloads one, through the same checked functions a generation uses

States: ok, missing, outdated (another version of the engine), broken (a file cut short). Checking only looks at names
and sizes: torch is not imported. The names shown to the user are in Services/VocalAi/AiInstaller.cs.
"""
from __future__ import annotations

import json
import os
import shutil
import socket
import subprocess
import sys
import threading
import urllib.error
from pathlib import Path

import fretformer
import verify

GENDER_MODEL = "model_chorus_bs_roformer_ep_267_sdr_24.1275.ckpt"
KARAOKE_MODEL = "mel_band_roformer_karaoke_aufr33_viperx_sdr_10.1956.ckpt"
BYTES = {
    "f7e0c4bc-ba3fe64a.th": 84141271, "d12395a8-e57c48e6.th": 84141271, "92cfc3b6-ef3bcb9c.th": 84141271,
    "04573f0d-f3cf25b2.th": 84141271, "5c90dfd2-34c22ccb.th": 54996327, "beat_this-final0.ckpt": 81058141,
    KARAOKE_MODEL: 913096801, GENDER_MODEL: 527121477, "rmvpe/model.pt": 368492925, "some/model.ckpt": 470801253,
}
HF_WEIGHTS = {
    "facebook/wav2vec2-large-960h-lv60-self": ("pytorch_model.bin", 1262055246),
    "jonatasgrosman/wav2vec2-large-xlsr-53-spanish": ("pytorch_model.bin", 1262101911),
    "speechbrain/spkrec-ecapa-voxceleb": ("embedding_model.ckpt", 83316686),
    "m-a-p/MERT-v1-95M": ("pytorch_model.bin", 377552987),
}
FF3_PARTS = ("guitar", "bass", "drums")
FF3_PACK = {p: f"fretformer-3-{p}" for p in FF3_PARTS}
FF3_ENGINE_MB, FF3_SHARED_MB = 340, 305
FF3_PART_MB = {"guitar": 403, "bass": 291, "drums": 370}


class Store:
    """Where everything goes (the same places the generators look in)."""

    def __init__(self, ai: Path):
        self.ai = ai
        self.torch = Path(os.environ.get("TORCH_HOME") or ai / "torch") / "hub" / "checkpoints"
        self.hf = Path(os.environ.get("HF_HOME") or ai / "hf") / "hub"
        self.uvr = Path(os.environ.get("MLE_UVR_DIR") or ai / "uvr")
        self.rmvpe = Path(os.environ.get("MLE_RMVPE_DIR") or ai / "rmvpe")
        self.some = Path(os.environ.get("MLE_SOME_DIR") or ai / "some")
        self.strum = ai / "strum"
        self.ff3 = fretformer.root(ai)

    def repo(self, name: str, hub: Path | None = None) -> Path:
        return (hub or self.hf) / f"models--{name.replace('/', '--')}"


# ── state ────────────────────────────────────────────────────────────────

def _files(paths: dict[Path, int], markers=()) -> tuple[str, float]:
    """(state, MB still to download) of files with a known size."""
    left = {p: n for p, n in paths.items() if not p.exists() or p.stat().st_size != n}
    broken = any(p.exists() for p in left) or any(m.exists() for m in markers)
    return ("broken" if broken else "missing" if left else "ok"), sum(left.values()) / 1e6


def _hf(st: Store, name: str, hub: Path | None = None) -> tuple[str, float]:
    folder = st.repo(name, hub) / "snapshots" / verify.HF[name][0]
    big, size = HF_WEIGHTS[name]
    state, mb = _files({folder / big: size}, [verify.hf_marker(st.repo(name, hub))])
    if state == "ok" and not all((folder / f).exists() for f in verify.HF[name][1]):
        return "broken", 1.0
    return state, mb


def _demucs(st):
    return _files({st.torch / f: BYTES[f] for names in verify.DEMUCS.values() for f in names})


def _uvr(st, name):
    state, mb = _files({st.uvr / name: BYTES[name]}, [verify.separator_marker(st.uvr, name)])
    if state == "ok" and not all((st.uvr / f).exists() for f in verify.separator_files(name)):
        return "broken", 1.0
    return state, mb


def _some(st):
    found = list(st.some.rglob("*.ckpt"))
    return _files({found[0] if found else st.some / "model.ckpt": BYTES["some/model.ckpt"]})


def _mert(st):
    default = Path.home() / ".cache" / "huggingface" / "hub"        # charter_model.Mert reads it there too
    return ("ok", 0.0) if _hf(st, "m-a-p/MERT-v1-95M", default)[0] == "ok" else _hf(st, "m-a-p/MERT-v1-95M")


def _ff3_folder(src: Path, base: Path, part: str) -> bool:
    theirs = fretformer.installed_autochart_models()
    return bool(theirs and fretformer.models_complete(src, theirs, part)) or fretformer.models_complete(src, base / "models", part)


def _ff3(st):
    everything = FF3_ENGINE_MB + FF3_SHARED_MB + sum(FF3_PART_MB.values())
    if not fretformer.source_ready(st.ff3):
        old = (st.ff3 / fretformer.MARKER).exists()
        return ("outdated" if old else "missing"), everything
    left = [p for p in FF3_PARTS if not _ff3_folder(st.ff3 / "src", st.ff3, p)]
    if left:
        return "missing", sum(FF3_PART_MB[p] for p in left) + (FF3_SHARED_MB if len(left) == 3 else 0)
    return ("missing", 35) if fretformer.node_ok() else ("ok", 0.0)


def _strum(st):
    import chartai
    left = chartai.missing_checkpoints(st.strum)
    mb = sum(chartai.CHECKPOINT_MB.get(m, 50) for m in left)
    if chartai.source_ok(st.strum):
        return ("missing", mb) if left else ("ok", 0.0)
    return ("outdated" if (chartai.src_dir(st.strum) / chartai.SOURCE_MARKER).exists() else "missing"), mb + 10


CHECKS = {
    "demucs": _demucs,
    "karaoke": lambda st: _uvr(st, KARAOKE_MODEL),
    "align-es": lambda st: _hf(st, "jonatasgrosman/wav2vec2-large-xlsr-53-spanish"),
    "align-en": lambda st: _hf(st, "facebook/wav2vec2-large-960h-lv60-self"),
    "rmvpe": lambda st: _files({st.rmvpe / "model.pt": BYTES["rmvpe/model.pt"]}),
    "some": _some,
    "duet": lambda st: _uvr(st, GENDER_MODEL),
    "singers": lambda st: _hf(st, "speechbrain/spkrec-ecapa-voxceleb"),
    "beat": lambda st: _files({st.torch / "beat_this-final0.ckpt": BYTES["beat_this-final0.ckpt"]}),
    "mert": _mert,
    "strum": _strum,
    "fretformer3": _ff3,
}


def check_all(st: Store) -> list[dict]:
    out = []
    for cid, look in CHECKS.items():
        try:
            state, mb = look(st)
        except Exception as e:  # noqa: BLE001 — one unreadable folder does not hide the others
            print(f"{cid}: {type(e).__name__}: {e}", file=sys.stderr)
            state, mb = "missing", 0.0
        out.append({"id": cid, "state": state, "mb": round(mb, 1)})
    return out


# ── install ──────────────────────────────────────────────────────────────

def _drop_wrong_size(paths: dict[Path, int]):
    """A file cut short by an older version, which downloaded straight to the final name."""
    for p, n in paths.items():
        if p.exists() and p.stat().st_size != n:
            p.unlink()


def _install_demucs(st, _say):
    _drop_wrong_size({st.torch / f: BYTES[f] for names in verify.DEMUCS.values() for f in names})
    for name in verify.DEMUCS:
        verify.demucs_weights(name)


def _install_uvr(st, name):
    import logging
    from audio_separator.separator import Separator
    st.uvr.mkdir(parents=True, exist_ok=True)
    _drop_wrong_size({st.uvr / name: BYTES[name]})
    sep = Separator(log_level=logging.ERROR, model_file_dir=str(st.uvr), output_dir=str(st.uvr))
    verify.separator_download(sep, name)
    for f in st.uvr.glob(f"{name}.*.partial"):                      # left by a download that was stopped
        f.unlink(missing_ok=True)


def _install_hf(st, name):
    folder = st.repo(name) / "snapshots" / verify.HF[name][0]
    big, size = HF_WEIGHTS[name]
    p = folder / big
    if p.exists() and p.stat().st_size != size:
        p.resolve().unlink()
        p.unlink(missing_ok=True)
    verify.hf_snapshot(name)
    for f in (st.repo(name) / "blobs").glob("*.incomplete"):       # left by a download that was stopped
        f.unlink(missing_ok=True)


def _install_rmvpe(st, _say):
    _drop_wrong_size({st.rmvpe / "model.pt": BYTES["rmvpe/model.pt"]})
    import rmvpe
    rmvpe.ensure_weights(st.rmvpe)


def _install_some(st, _say):
    _drop_wrong_size({p: BYTES["some/model.ckpt"] for p in st.some.rglob("*.ckpt")})
    import vocal_some
    vocal_some.ensure_weights(st.some)


def _install_beat(st, _say):
    from beat_this.inference import CHECKPOINT_URL
    ckpt = st.torch / "beat_this-final0.ckpt"
    _drop_wrong_size({ckpt: BYTES[ckpt.name]})
    if not ckpt.exists():
        verify.fetch(f"{CHECKPOINT_URL}/final0.ckpt", ckpt, verify.SHA256[ckpt.name])


def _install_ff3(st, say):
    if fretformer.node_ok():
        say("Descargando Node.js (lo necesita Fretformer 3)…")
        fretformer.install_node(st.ai)
    src = fretformer.install_source(st.ff3, lambda _stage, _pct, msg: say(msg))
    for part in FF3_PARTS:
        if _ff3_folder(src, st.ff3, part):
            continue
        say(f"Descargando Fretformer 3 para {fretformer.NAME_ES[part]}…")
        p = subprocess.run([shutil.which("node") or "node", str(Path(__file__).with_name("ff3_models.cjs")), str(src),
                            str(st.ff3 / "models"), str(st.ff3 / "user"), FF3_PACK[part]],
                           capture_output=True, text=True, encoding="utf-8", errors="replace")
        if p.returncode or not fretformer.models_complete(src, st.ff3 / "models", part):
            raise RuntimeError(f"No se pudo descargar Fretformer 3 para {fretformer.NAME_ES[part]}: {p.stderr.strip()[-400:]}")


INSTALLS = {
    "demucs": _install_demucs,
    "karaoke": lambda st, _say: _install_uvr(st, KARAOKE_MODEL),
    "align-es": lambda st, _say: _install_hf(st, "jonatasgrosman/wav2vec2-large-xlsr-53-spanish"),
    "align-en": lambda st, _say: _install_hf(st, "facebook/wav2vec2-large-960h-lv60-self"),
    "rmvpe": _install_rmvpe,
    "some": _install_some,
    "duet": lambda st, _say: _install_uvr(st, GENDER_MODEL),
    "singers": lambda st, _say: _install_hf(st, "speechbrain/spkrec-ecapa-voxceleb"),
    "beat": _install_beat,
    "mert": lambda st, _say: _install_hf(st, "m-a-p/MERT-v1-95M"),
    "fretformer3": _install_ff3,
}                                                                  # STRUM: chartai.py install


def _watched(st: Store, cid: str) -> list[Path]:
    hf = {"align-es": "jonatasgrosman/wav2vec2-large-xlsr-53-spanish", "align-en": "facebook/wav2vec2-large-960h-lv60-self",
          "singers": "speechbrain/spkrec-ecapa-voxceleb", "mert": "m-a-p/MERT-v1-95M"}
    return {"demucs": [st.torch], "beat": [st.torch], "karaoke": [st.uvr], "duet": [st.uvr], "rmvpe": [st.rmvpe],
            "some": [st.some], "fretformer3": [st.ff3, st.ai / "node"]}.get(cid) or [st.repo(hf[cid])]


def _size(folders: list[Path]) -> int:
    n = 0
    for folder in folders:
        for root, _, names in os.walk(folder):
            for f in names:
                try:
                    n += os.lstat(os.path.join(root, f)).st_size
                except OSError:
                    pass
    return n


def install(st: Store, cid: str, progress) -> None:
    """One component. The progress is what grows on disk: every downloader writes there, each in its own way."""
    state, mb = CHECKS[cid](st)
    if state == "ok":
        progress(cid, 100, "Ya estaba instalado")
        return
    socket.setdefaulttimeout(60)
    message = ["Descargando…"]
    folders, stop = _watched(st, cid), threading.Event()
    start = _size(folders)
    # the zips are on disk next to what comes out of them
    total = max(1.0, mb) * (1.9 if cid in ("rmvpe", "some") else 1.0)

    def watch():
        while not stop.wait(1.0):
            got = max(0.0, (_size(folders) - start) / 1e6)
            progress(cid, min(99.0, 100 * got / total), f"{message[0]} {min(got, total):.0f} de {total:.0f} MB")

    th = threading.Thread(target=watch, daemon=True)
    th.start()
    try:
        INSTALLS[cid](st, lambda m: message.__setitem__(0, m))
    except (urllib.error.URLError, ConnectionError, TimeoutError) as e:
        raise RuntimeError(f"No se pudo descargar (¿hay conexión?): {e}") from e
    finally:
        stop.set()
        th.join()
    state, _ = CHECKS[cid](st)
    if state != "ok":
        raise RuntimeError("La descarga terminó, pero faltan archivos. Vuelve a intentarlo.")
    progress(cid, 100, "Listo")
