"""
Step 2a — every chart of the library as training data (symbolic part; no audio yet).

    python extract_charts.py [--force]

Writes _work/charts/<id>.pkl (library.read_song) and _work/manifest.json: one row per song with its
split (train / val / test), which parts and difficulties it has, its stems, delay and genre.
Reads the library only.
"""
from __future__ import annotations

import json
import pickle
import sys
import time
from concurrent.futures import ProcessPoolExecutor, as_completed
from pathlib import Path

from library import LIB, WORK, bench_songs, read_song, scan, song_id, split_of

OUT = WORK / "charts"


def one(folder: str, force: bool) -> dict:
    folder = Path(folder)
    sid = song_id(folder)
    dst = OUT / f"{sid}.pkl"
    try:
        if dst.exists() and not force:
            song = pickle.loads(dst.read_bytes())
        else:
            song = read_song(folder)
            dst.write_bytes(pickle.dumps(song, protocol=pickle.HIGHEST_PROTOCOL))
    except Exception as e:                                   # noqa: BLE001 — a broken chart is skipped
        return {"id": sid, "folder": folder.relative_to(LIB).as_posix(), "error": f"{type(e).__name__}: {e}"}
    ini = song["ini"]
    return {
        "id": sid, "folder": song["folder"],
        "artist": ini.get("artist", ""), "name": ini.get("name", ""), "genre": ini.get("genre", ""),
        "charter": ini.get("charter", ini.get("frets", "")), "delay": ini.get("delay", "0"),
        "audio": sorted(song["audio"]),
        "parts": {p: {d: int(len(a)) for d, a in diffs.items()} for p, diffs in song["parts"].items()},
        "vocals": {t: int(len(a)) for t, a in song["vocals"].items()},
        "tempos": len(song["tempos"]),
    }


def main():
    force = "--force" in sys.argv
    OUT.mkdir(parents=True, exist_ok=True)
    folders = scan()
    bench = bench_songs()
    print(f"{len(folders)} canciones con notes.mid; {len(bench)} del banco quedan fuera del entrenamiento")
    t0 = time.time()
    rows = []
    with ProcessPoolExecutor(max_workers=10) as ex:
        futs = [ex.submit(one, str(f), force) for f in folders]
        for i, fut in enumerate(as_completed(futs), 1):
            rows.append(fut.result())
            if i % 250 == 0:
                print(f"  {i}/{len(folders)}  {time.time() - t0:.0f} s", flush=True)
    for r in rows:
        if "error" not in r:
            r["split"] = split_of({"folder": r["folder"], "ini": {"artist": r["artist"]}}, bench)
    rows.sort(key=lambda r: r["folder"].lower())
    (WORK / "manifest.json").write_text(json.dumps(rows, ensure_ascii=False, indent=0), encoding="utf-8")
    ok = [r for r in rows if "error" not in r]
    bad = [r for r in rows if "error" in r]
    print(f"listo en {time.time() - t0:.0f} s: {len(ok)} leídas, {len(bad)} con error")
    for r in bad[:10]:
        print("  ERROR", r["folder"], r["error"])
    for s in ("train", "val", "test"):
        print(f"  {s:5s} {sum(r['split'] == s for r in ok)}")
    for part in ("guitar", "bass", "drums", "keys"):
        full = sum(all(d in r["parts"].get(part, {}) for d in ("expert", "hard", "medium", "easy")) for r in ok)
        print(f"  {part:6s} con las 4 dificultades: {full}")
    print(f"  delay distinto de 0: {sum(r['delay'] not in ('', '0', '0.0') for r in ok)}")


if __name__ == "__main__":
    main()
