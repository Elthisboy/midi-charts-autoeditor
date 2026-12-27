"""
RMVPE (Wei et al., 2023): a vocal pitch estimator trained to read the singing voice even with
accompaniment left in the stem. The network code comes from openvpi/SOME's modules/rmvpe (MIT, see
LICENSE-SOME-openvpi.txt); the weights are yxlllc/RMVPE's release "rmvpe.zip" (model.pt), downloaded
on first use.

    f0, conf = RmvpePitch(path, device).predict(y16k)     # one value every 10 ms
"""
from __future__ import annotations

import urllib.request
import zipfile
from pathlib import Path

import numpy as np
import torch

import verify      # tools/vocalai, on sys.path like every script that uses this package

from .constants import MEL_FMAX, MEL_FMIN, N_MELS, SAMPLE_RATE, WINDOW_LENGTH
from .model import E2E0
from .spec import MelSpectrogram
from .utils import to_local_average_f0

WEIGHTS_URL = "https://github.com/yxlllc/RMVPE/releases/download/230917/rmvpe.zip"


def ensure_weights(folder: Path) -> Path:
    """model.pt in folder, downloaded (≈ 180 MB zip) the first time."""
    folder.mkdir(parents=True, exist_ok=True)
    pt = folder / "model.pt"
    if pt.exists():
        return pt
    tmp = folder / "rmvpe.zip.part"
    urllib.request.urlretrieve(WEIGHTS_URL, tmp)
    with zipfile.ZipFile(tmp) as z:
        name = next(n for n in z.namelist() if n.endswith("model.pt"))
        part = folder / "model.pt.part"
        with z.open(name) as src, open(part, "wb") as dst:
            dst.write(src.read())
    tmp.unlink(missing_ok=True)
    verify.check(part, verify.SHA256["rmvpe/model.pt"])
    part.replace(pt)
    return pt


class RmvpePitch:
    def __init__(self, weights: Path, device: str = "cpu"):
        self.device = device
        self.model = E2E0(4, 1, (2, 2)).eval().to(device)
        ckpt = torch.load(str(weights), map_location=device)
        self.model.load_state_dict(ckpt["model"], strict=False)
        self.mel = MelSpectrogram(N_MELS, SAMPLE_RATE, WINDOW_LENGTH, 160, None, MEL_FMIN, MEL_FMAX).to(device)

    @torch.no_grad()
    def predict(self, y16k: np.ndarray, chunk_s: float = 30.0, thred: float = 0.03):
        """f0 (Hz, 0 = unvoiced) and the model's salience (0–1) every 10 ms, in 30 s chunks."""
        hop = 160
        f0s, confs = [], []
        step = int(chunk_s * SAMPLE_RATE)
        for a in range(0, max(1, len(y16k)), step):
            seg = torch.from_numpy(np.ascontiguousarray(y16k[a:a + step], dtype=np.float32))[None].to(self.device)
            mel = self.mel(seg, center=True)
            n = mel.shape[-1]
            mel = torch.nn.functional.pad(mel, (0, 32 * ((n - 1) // 32 + 1) - n))
            hidden = self.model(mel)[:, :n]
            keep = n if a + step >= len(y16k) else step // hop      # chunks join on the 10 ms grid
            f0s.append(to_local_average_f0(hidden, thred=thred)[:keep])
            confs.append(hidden.max(dim=2)[0].squeeze(0).cpu().numpy()[:keep])
        frames = len(y16k) // hop + 1
        f0 = np.concatenate(f0s)[:frames]
        conf = np.concatenate(confs)[:frames]
        return f0.astype(np.float64), conf.astype(np.float64)
