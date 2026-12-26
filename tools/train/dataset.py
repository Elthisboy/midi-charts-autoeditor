"""
Step 2c — the training pairs for the charter model: audio features (features.py) and, at the same
grid positions (12 per beat), what the official chart plays.

    python dataset.py check        # how well the charts sit on the grid + size of the dataset

grid_targets(song, ticks) → {part: (N, 4) uint8 chord shape per difficulty (expert, hard, medium, easy;
bit l = lane l, bit 5 = open, 0 = nothing), plus (N, 4) uint8 flags (1 tail, 2 forced HOPO, 4 tap,
8 tom / cymbal on drums)}. A note goes to the nearest grid position; notes that fall between positions
(32nds, quintuplets…) are counted in `check` as off-grid.
"""
from __future__ import annotations

import json
import pickle
import sys
from pathlib import Path

import numpy as np

from library import DIFFS, F_HOPO, F_TAP, F_TOM, WORK

FEAT = WORK / "features"
PARTS = ("guitar", "bass", "drums", "keys")


def load_song(sid: str) -> dict:
    return pickle.loads((WORK / "charts" / f"{sid}.pkl").read_bytes())


def load_features(sid: str) -> dict[str, np.ndarray]:
    with np.load(FEAT / f"{sid}.npz") as d:
        return {k: d[k] for k in d.files}


def grid_targets(song: dict, ticks: np.ndarray) -> tuple[dict[str, np.ndarray], dict[str, np.ndarray], dict]:
    tpb = song["tpb"]
    step = tpb / 12
    shapes, flags = {}, {}
    stats = {"notes": 0, "off_grid": 0, "outside": 0}
    for part in PARTS:
        gems = song["parts"].get(part)
        if not gems:
            continue
        sh = np.zeros((len(ticks), len(DIFFS)), np.uint8)
        fl = np.zeros((len(ticks), len(DIFFS)), np.uint8)
        for k, d in enumerate(DIFFS):
            notes = gems.get(d)
            if notes is None:
                continue
            pos = notes["start"] / step
            idx = np.round(pos).astype(np.int64)
            off = np.abs(pos - idx) > 0.25                 # more than 1/48 beat away from the grid
            inside = (idx >= 0) & (idx < len(ticks))
            stats["notes"] += len(notes)
            stats["off_grid"] += int(off.sum())
            stats["outside"] += int((~inside).sum())
            for n, i, ok in zip(notes, idx, inside):
                if not ok:
                    continue
                lane = 5 if n["lane"] == 7 else int(n["lane"])
                sh[i, k] |= 1 << lane
                f = 0
                if part != "drums" and n["end"] - n["start"] > tpb / 3:
                    f |= 1
                if n["flags"] & F_HOPO:
                    f |= 2
                if n["flags"] & F_TAP:
                    f |= 4
                if part == "drums" and n["flags"] & F_TOM:
                    f |= 8
                fl[i, k] |= f
        shapes[part] = sh
        flags[part] = fl
    return shapes, flags, stats


def cmd_check():
    man = json.loads((WORK / "manifest.json").read_text(encoding="utf-8"))
    rows = [r for r in man if "error" not in r and (FEAT / f"{r['id']}.npz").exists()]
    tot = {"notes": 0, "off_grid": 0, "outside": 0}
    per_split: dict[str, dict[str, int]] = {}
    hours: dict[str, float] = {}
    positions = 0
    stems_full = 0
    for r in rows:
        song = load_song(r["id"])
        with np.load(FEAT / f"{r['id']}.npz") as f:
            ticks, ms, mask = f["ticks"], f["ms"], f["stem_mask"]
        _, _, st = grid_targets(song, ticks)
        for k in tot:
            tot[k] += st[k]
        positions += len(ticks)
        stems_full += int(mask[:5].sum() >= 3)
        s = r["split"]
        hours[s] = hours.get(s, 0.0) + float(ms[-1]) / 3.6e6
        for p in PARTS:
            if "expert" in r["parts"].get(p, {}):
                per_split.setdefault(s, {}).setdefault(p, 0)
                per_split[s][p] += 1
    print(f"{len(rows)} canciones con audio y chart; {positions / 1e6:.1f} M posiciones de rejilla; "
          f"{stems_full} con pistas separadas")
    for s in ("train", "val", "test"):
        print(f"  {s:5s} {hours.get(s, 0):6.1f} h   {per_split.get(s, {})}")
    print(f"notas: {tot['notes']}, fuera de la rejilla de 12 por pulso: {tot['off_grid'] / max(1, tot['notes']):.2%}, "
          f"después del final del audio: {tot['outside']}")


if __name__ == "__main__":
    if (sys.argv[1:] or ["check"])[0] == "check":
        cmd_check()
