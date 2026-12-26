"""
Stand-in for the one ffmpeg call Autochart's engine makes (decode → f32le on stdout), so its pipeline
can run here without an ffmpeg binary:  -i <path|pipe:0> -ar <rate> -ac <channels> -f f32le -
Resampling with soxr (VHQ), as close to ffmpeg's default as matters for a benchmark.
"""
import io
import sys

import numpy as np
import soundfile as sf
import soxr


def main(argv):
    src = argv[argv.index("-i") + 1]
    rate = int(argv[argv.index("-ar") + 1]) if "-ar" in argv else None
    ch = int(argv[argv.index("-ac") + 1]) if "-ac" in argv else None
    data = io.BytesIO(sys.stdin.buffer.read()) if src in ("pipe:0", "-") else src
    y, sr = sf.read(data, dtype="float32", always_2d=True)
    if ch == 1:
        y = y.mean(axis=1, keepdims=True)
    elif ch == 2 and y.shape[1] == 1:
        y = np.repeat(y, 2, axis=1)
    elif ch and y.shape[1] > ch:
        y = y[:, :ch]
    if rate and rate != sr:
        y = soxr.resample(y, sr, rate, quality="VHQ").astype(np.float32)
    sys.stdout.buffer.write(np.ascontiguousarray(y, dtype="<f4").tobytes())


if __name__ == "__main__":
    main(sys.argv[1:])
