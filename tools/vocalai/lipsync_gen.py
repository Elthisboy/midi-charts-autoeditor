"""
Lipsync for YARG (generated-lipsync.milo_xbox) from the lyrics and vocal notes of a song, with yarg-lipsync
(github.com/Pharylon/yarg-lipsync, MIT; vendored in lipsync/, see lipsync/UPSTREAM.md) and Spanish
pronunciation (lipsync/spanish.py).

    python lipsync_gen.py <song folder> [--midi notes.mid] [--language auto|es|en] [--engine network|rules]
                          [--output file] [--dry-run]

Prints one JSON line (the result) on stdout: {"status": "written" | "would_write" | "own_lipsync" |
"no_vocals" | "no_midi", "language": ..., ...}. A song folder with lipsync of its own is never written to.
Needs only numpy and mido.
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from lipsync import generate  # noqa: E402


def main() -> int:
    parser = argparse.ArgumentParser(description="Lipsync para YARG desde la letra y las notas de voz")
    parser.add_argument("folder")
    parser.add_argument("--midi", help="notes.mid to read (default: the folder's notes.mid)")
    parser.add_argument("--language", default="auto", choices=["auto", "es", "en"])
    parser.add_argument("--engine", default="network", choices=["network", "rules"])
    parser.add_argument("--output", help="file to write (default: <folder>/generated-lipsync.milo_xbox)")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    try:
        result = generate.generate(Path(args.folder), Path(args.midi) if args.midi else None, args.language,
                                   args.engine, Path(args.output) if args.output else None, args.dry_run)
    except Exception as exc:  # noqa: BLE001 - reported to the editor
        print(json.dumps({"status": "error", "error": f"{type(exc).__name__}: {exc}"}, ensure_ascii=False))
        return 1
    print(json.dumps(result, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
