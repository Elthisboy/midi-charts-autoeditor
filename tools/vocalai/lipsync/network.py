"""The trained mouth network of yarg-lipsync, run with numpy (MidiLyricEditor port of the upstream
builder/MouthNetwork.cs; the weights file mouth-network.weights is the one that builder embeds).

It turns the phoneme on each 30 fps frame (phonemes.schedule) into the 30 mouth channel weights:
input rows per phoneme, ten residual blocks that each look `dilation` frames to either side, and a
sigmoid head. No torch needed, a song takes well under a second.
"""

from __future__ import annotations

import struct
from functools import lru_cache
from pathlib import Path

import numpy as np

WEIGHTS_PATH = Path(__file__).resolve().parent / "mouth-network.weights"
WEIGHTS_MAGIC = b"YLSW"
WEIGHTS_VERSION = 1
OUTPUT_COUNT = 30
ROCK_BAND_3_STYLE = 2  # the style the network is asked for: 0 Rock Band 1, 1 Rock Band 2, 2 Rock Band 3
MARGIN_FRAMES = 64  # silence before and after the song; the blocks see 62 frames to either side
BLOCK_DILATIONS = (1, 2, 4, 8, 16, 1, 2, 4, 8, 16)


def _read_tensors(path: Path) -> tuple[int, dict[str, np.ndarray]]:
    data = path.read_bytes()
    if data[:4] != WEIGHTS_MAGIC:
        raise ValueError("mouth-network.weights is not in the expected format")
    version, width, count = struct.unpack_from("<3I", data, 4)
    if version != WEIGHTS_VERSION:
        raise ValueError(f"unknown weights version {version}")
    position = 16
    tensors: dict[str, np.ndarray] = {}
    for _ in range(count):
        (name_length,) = struct.unpack_from("<I", data, position)
        position += 4
        name = data[position:position + name_length].decode("ascii")
        position += name_length
        (dimension_count,) = struct.unpack_from("<I", data, position)
        position += 4
        shape = struct.unpack_from(f"<{dimension_count}I", data, position)
        position += 4 * dimension_count
        value_count = int(np.prod(shape)) if shape else 1
        tensors[name] = np.frombuffer(data, dtype="<f4", count=value_count, offset=position).reshape(shape)
        position += 4 * value_count
    return width, tensors


class MouthNetwork:
    def __init__(self, path: Path = WEIGHTS_PATH):
        self.width, t = _read_tensors(path)
        self.input_by_phoneme = (t["no_audio"][None, :] + t["phoneme_embedding.weight"]
                                 + t["style_embedding.weight"][ROCK_BAND_3_STYLE][None, :]).astype(np.float32)
        self.blocks = []
        for index, dilation in enumerate(BLOCK_DILATIONS):
            first = t[f"blocks.{index}.first.linear.weight"]  # [width, 3 * width]: three taps side by side
            taps = [np.ascontiguousarray(first[:, tap * self.width:(tap + 1) * self.width].T) for tap in range(3)]
            self.blocks.append((dilation, float(t[f"blocks.{index}.gain"][0]), taps,
                                t[f"blocks.{index}.first.linear.bias"],
                                np.ascontiguousarray(t[f"blocks.{index}.second.weight"].T),
                                t[f"blocks.{index}.second.bias"]))
        self.head_weights = np.ascontiguousarray(t["head.weight"].T)
        self.head_bias = t["head.bias"]
        if self.head_bias.shape[0] != OUTPUT_COUNT:
            raise ValueError("the network does not have the expected outputs")

    def predict(self, phoneme_by_frame: np.ndarray) -> np.ndarray:
        """Mouth weights 0-1, float32 [frames, OUTPUT_COUNT]."""
        frame_count = len(phoneme_by_frame)
        padded = np.zeros(frame_count + 2 * MARGIN_FRAMES, dtype=np.int64)
        padded[MARGIN_FRAMES:MARGIN_FRAMES + frame_count] = np.asarray(phoneme_by_frame, dtype=np.int64)
        activations = self.input_by_phoneme[padded]
        total = len(padded)
        for dilation, gain, taps, first_bias, second_weights, second_bias in self.blocks:
            rectified = np.maximum(activations, 0.0)
            hidden = np.broadcast_to(first_bias, activations.shape).copy()
            for tap, weights in enumerate(taps):
                offset = (tap - 1) * dilation  # this tap reads frame + offset
                product = rectified @ weights
                if offset == 0:
                    hidden += product
                elif offset > 0:
                    hidden[:total - offset] += product[offset:]
                else:
                    hidden[-offset:] += product[:total + offset]
            np.maximum(hidden, 0.0, out=hidden)
            activations = activations + gain * (hidden @ second_weights + second_bias)
        song = np.maximum(activations[MARGIN_FRAMES:MARGIN_FRAMES + frame_count], 0.0)
        logits = song @ self.head_weights + self.head_bias
        return (1.0 / (1.0 + np.exp(-np.clip(logits, -60.0, 60.0)))).astype(np.float32)


@lru_cache(maxsize=1)
def built_in() -> MouthNetwork:
    return MouthNetwork()
