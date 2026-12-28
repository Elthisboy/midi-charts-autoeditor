"""SHA-256 of the model files downloaded on first use: a file that is not the expected one is deleted
before anything loads it (torch checkpoints can run code). Hashes of 2026-12-27; a model changed on
purpose needs its new hash here. STRUM's are in chartai.CHECKPOINTS, next to their paths. Autochart
checks its own models."""
from __future__ import annotations

import hashlib
import urllib.request
from pathlib import Path

SHA256 = {
    # RMVPE (model.pt inside rmvpe.zip) and SOME (inside its release zip)
    "rmvpe/model.pt": "19dc1809cf4cdb0a18db93441816bc327e14e5644b72eeaae5220560c6736fe2",
    "some/model.ckpt": "aa710fce920b4dae281b0e6cc2acba83345d82ee62d51f7bafeb29636f28f97c",
    "some/config.yaml": "3719983d1fbc95d804c38fd08fb956a18a467417b52e295c57ccc35f30910910",
    "beat_this-final0.ckpt": "8c328b45f59d8dd3dff219253ff6a8d6482be57d0133a29140e2febbf8eb8331",
    # audio-separator: lead / backing split and the optional six-stem model
    "mel_band_roformer_karaoke_aufr33_viperx_sdr_10.1956.ckpt": "1de20d459332fe8869aeb01327a31df0032262706e1365114e852dc271779813",
    "mel_band_roformer_karaoke_aufr33_viperx_sdr_10.1956_config.yaml": "b35077d94861f068097cce1a5e54633c055e7dcc2613eade4e4dc7c7c9c3f48b",
    "model_chorus_bs_roformer_ep_267_sdr_24.1275.ckpt": "123c00786bdbc6bd462dddb35cd21fd6ae99ab8319f93f63a8abc1012e593d94",
    "config_chorus_male_female_bs_roformer.yaml": "363ef6bef5f0fd89b69e6e0f90dcc102dec6aaeb6e55790cae1796bebdf5097e",
    "BS-Roformer-SW.ckpt": "24e7d35ee9c64415673d3fd33e06a67cac2c103c5df6267ba1576459c775916e",
    "BS-Roformer-SW.yaml": "b558996f1e25eb48798bd6502505a5de94c4f966d6edfb1a0420f06cc40b501a",
    # Demucs (the name carries only the first 8 digits, which is all torch.hub checks)
    "f7e0c4bc-ba3fe64a.th": "ba3fe64ae8ef66ac9a4857222ce48efbdc5eb3ad375cb79dd13debee5aaa4066",
    "d12395a8-e57c48e6.th": "e57c48e6b0e38af4f7118d7bd08c49f0a0c0edf7d09143bdd902ea0d237303e6",
    "92cfc3b6-ef3bcb9c.th": "ef3bcb9c8b40d14ae5d51b6db2587339cc12c6b77c0be151ce6d69002e087bf2",
    "04573f0d-f3cf25b2.th": "f3cf25b222c4eed7cd49dd8b2c9597d50c18bd154090f7b919cfa5f93cf22c49",
    "5c90dfd2-34c22ccb.th": "34c22ccb381c6f9fdbf324f04e1e2fe21aaaf293f5ded163a162697ff9a02ddd",
}
CONFIG = {"model_chorus_bs_roformer_ep_267_sdr_24.1275.ckpt": "config_chorus_male_female_bs_roformer.yaml"}
DEMUCS_URL = "https://dl.fbaipublicfiles.com/demucs/hybrid_transformer/"
DEMUCS = {"htdemucs_ft": ["f7e0c4bc-ba3fe64a.th", "d12395a8-e57c48e6.th", "92cfc3b6-ef3bcb9c.th", "04573f0d-f3cf25b2.th"],
          "htdemucs_6s": ["5c90dfd2-34c22ccb.th"]}

# Hugging Face: a fixed commit, and the SHA-256 of what is unpickled or run from it
HF = {
    "facebook/wav2vec2-large-960h-lv60-self": ("54074b1c16f4de6a5ad59affb4caa8f2ea03a119", {
        "pytorch_model.bin": "00b604cf4d28e86559e8adaeb3a186daa89dc37f5ab216771a0a15a26db0de9f"}),
    "jonatasgrosman/wav2vec2-large-xlsr-53-spanish": ("96d7e9b4e4a78af515a3c6d3cee7c0826045d276", {
        "pytorch_model.bin": "41c110e55d2eac8c79486ad87dbe8f9527ed034fe087a6adf03c891eeba914c1"}),
    "speechbrain/spkrec-ecapa-voxceleb": ("0f99f2d0ebe89ac095bcc5903c4dd8f72b367286", {
        "hyperparams.yaml": "6f78854fa04ba59e761437b76a2575d3aba5e5016de3e9b69f0c9a5077fb1a41",
        "embedding_model.ckpt": "0575cb64845e6b9a10db9bcb74d5ac32b326b8dc90352671d345e2ee3d0126a2",
        "classifier.ckpt": "fd9e3634fe68bd0a427c95e354c0c677374f62b3f434e45b78599950d860d535",
        "mean_var_norm_emb.ckpt": "cd70225b05b37be64fc5a95e24395d804231d43f74b2e1e5a513db7b69b34c33",
        "label_encoder.txt": "e13c3a167bb4112685670ee896d20e2b565af16b3a4ceeaa8689fa4d22adb8b9"}),
    "m-a-p/MERT-v1-95M": ("12af15fef9d0ac838c3f475bfbbf26d2060dd4f5", {
        "configuration_MERT.py": "ae0ec2bab8f59c724ba9878a7c20b67210189536ea62d34a56775968e9decb03",
        "modeling_MERT.py": "6c3ee73cef6f0c30ef494f88d96f891fa6925ffe663fa391b512f4b57abecc6c",
        "pytorch_model.bin": "a2b8b747f72c06e0595aeae41ae5473f4364938c6b39b2c58be38c48e6bd3fcd"}),
}


def check(path: Path, expected: str) -> None:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for buf in iter(lambda: f.read(1 << 20), b""):
            h.update(buf)
    if h.hexdigest() != expected:
        Path(path).resolve().unlink()     # the Hugging Face cache may hold a link: the data goes too
        Path(path).unlink(missing_ok=True)
        raise RuntimeError(f"La descarga de «{Path(path).name.removesuffix('.part')}» no es el archivo esperado "
                           "(SHA-256 distinto) y se ha borrado. Vuelve a intentarlo.")


def fetch(url: str, dest: Path, expected: str) -> Path:
    """url → dest, which only appears once its hash is right."""
    tmp = dest.with_name(dest.name + ".part")
    dest.parent.mkdir(parents=True, exist_ok=True)
    urllib.request.urlretrieve(url, tmp)
    check(tmp, expected)
    tmp.replace(dest)
    return dest


def demucs_weights(name: str) -> None:
    """Puts a Demucs model's files where torch.hub looks for them, checked, before demucs asks for it."""
    import torch
    folder = Path(torch.hub.get_dir()) / "checkpoints"
    for f in DEMUCS.get(name, []):
        if not (folder / f).exists():
            fetch(DEMUCS_URL + f, folder / f, SHA256[f])


def hf_marker(repo_folder: Path) -> Path:
    return repo_folder / ".mle-downloading"


def hf_snapshot(repo: str) -> str:
    """The local folder of a model in HF, downloaded and checked if it was not there."""
    from huggingface_hub import constants, snapshot_download
    mark = hf_marker(Path(constants.HF_HUB_CACHE) / f"models--{repo.replace('/', '--')}")
    rev, files = HF[repo]
    need = {"revision": rev, "allow_patterns": ["*.json", "*.yaml", "*.py", "*.txt", "*.ckpt", "pytorch_model.bin"]}
    try:                                                   # already here: no network needed
        folder = Path(snapshot_download(repo, local_files_only=True, **need))
        if not mark.exists() and all((folder / f).exists() for f in files):
            return str(folder)
    except Exception:  # noqa: BLE001
        pass
    mark.parent.mkdir(parents=True, exist_ok=True)
    mark.write_text("")                                    # stopped before the check: checked the next time
    folder = Path(snapshot_download(repo, **need))
    for f, sha256 in files.items():
        check(folder / f, sha256)
    mark.unlink(missing_ok=True)
    return str(folder)


def separator_marker(folder: Path, name: str) -> Path:
    return folder / (name + ".downloading")


def separator_files(name: str) -> list[str]:
    return [name, CONFIG.get(name) or name.removesuffix(".ckpt") + ("_config.yaml" if "karaoke" in name else ".yaml")]


def separator_download(sep, name: str) -> None:
    """audio-separator writes straight to the final name: a marker tells a download that was stopped halfway."""
    folder = Path(sep.model_file_dir)
    files, mark = separator_files(name), separator_marker(folder, name)
    if mark.exists():
        for f in files:
            if (folder / f).exists():
                try:
                    check(folder / f, SHA256[f])
                except RuntimeError:
                    pass                       # check deleted it
    new = [folder / f for f in files if not (folder / f).exists()]
    if new:
        mark.write_text("")
        sep.download_model_files(name)
        for p in new:
            check(p, SHA256[p.name])
    mark.unlink(missing_ok=True)


def separator_model(sep, name: str) -> None:
    """audio-separator's download + load, checking the files this run downloads. Other models load as before."""
    if name in SHA256:
        separator_download(sep, name)
    sep.load_model(name)
