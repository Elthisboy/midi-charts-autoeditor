"""Writes generated-lipsync.milo_xbox for one song folder (MidiLyricEditor's version of upstream
generate.py / builder SongLipsync.cs, chart only, with the song's language).

A folder that already has lipsync of its own (a .milo_xbox / .milo_ps3 / .milo_wii / .milo / .voc this
tool did not write) is never touched. The file is written under another name first and then moved, so a
half-written file never reaches the game.
"""

from __future__ import annotations

import os
from pathlib import Path

import numpy as np

from . import chart, face, milo, phonemes, rules, spanish

GENERATED_FILE_NAME = "generated-lipsync.milo_xbox"
LIPSYNC_ENDINGS = (".milo_xbox", ".milo_ps3", ".milo_wii", ".milo", ".voc")
LEAD_FRAMES = 3  # Rock Band 2+ lipsync runs this many frames ahead of the singing
SMALLEST_WEIGHT_KEPT = 0.02
TAIL_SECONDS = 2.0  # lipsync kept after the last sung note


def own_lipsync(song_folder: Path) -> Path | None:
    """A lipsync file in the folder that this tool did not write."""
    if not song_folder.is_dir():
        return None
    for path in sorted(song_folder.iterdir()):
        name = path.name.lower()
        if name == GENERATED_FILE_NAME or not path.is_file():
            continue
        if name.endswith(LIPSYNC_ENDINGS):
            return path
    return None


def lead_vocal_notes(midi_path: Path) -> list[chart.VocalNote] | None:
    """The sung notes of PART VOCALS (else HARM1), or None."""
    if not midi_path.exists():
        return None
    parts = chart.read_vocal_parts(midi_path)
    notes = parts.get(0) or parts.get(1)
    for note in notes or []:
        note.lyric = fix_text(note.lyric)
    return notes


def fix_text(text: str) -> str:
    """mido reads lyric events as Latin-1, but charts (ours included) write them in UTF-8: "Ã±" is "ñ".
    A non-breaking space (two syllables sung on one note, "co e") is a plain space."""
    try:
        text = text.encode("latin1").decode("utf-8")
    except (UnicodeEncodeError, UnicodeDecodeError):
        pass  # really Latin-1 (or already fine)
    return text.replace("\u00a0", " ")


def ini_language(song_folder: Path) -> str | None:
    """song.ini's `language` value, if any."""
    path = song_folder / "song.ini"
    if not path.exists():
        return None
    for encoding in ("utf-8-sig", "latin1"):
        try:
            lines = path.read_text(encoding=encoding).splitlines()
            break
        except UnicodeDecodeError:
            continue
    else:
        return None
    for line in lines:
        key, sep, value = line.partition("=")
        if sep and key.strip().lower() == "language":
            return value.strip()
    return None


def mouth_by_network(notes: list[chart.VocalNote], frame_count: int, language: str) -> np.ndarray:
    from . import network
    syllables, _, _ = phonemes.syllables_with_phonemes(notes, language)
    schedule = phonemes.schedule(syllables, frame_count, milo.FRAMES_PER_SECOND)
    mouth = network.built_in().predict(schedule)
    led = np.concatenate([mouth[LEAD_FRAMES:], np.zeros((LEAD_FRAMES, mouth.shape[1]), mouth.dtype)])
    return np.where(led < SMALLEST_WEIGHT_KEPT, 0.0, led).astype(np.float32)


def build_lipsync(notes: list[chart.VocalNote], language: str, engine: str = "network") -> milo.Lipsync:
    """Mouth (network or rules) plus brows and blinks, as file-ready 0-255 weights."""
    frame_count = int((notes[-1].end + TAIL_SECONDS) * milo.FRAMES_PER_SECOND)
    if engine == "rules":
        mouth = rules.mouth_for_notes(notes, frame_count, language)
    else:
        mouth = mouth_by_network(notes, frame_count, language)
    weights = np.concatenate([mouth, face.face_track(mouth)], axis=1)
    return milo.Lipsync(milo.MOUTH_CHANNELS + milo.FACE_CHANNELS,
                        np.clip(np.rint(weights * 255.0), 0, 255).astype(np.uint8))


def generate(song_folder: Path, midi_path: Path | None = None, language: str = "auto", engine: str = "network",
             output: Path | None = None, dry_run: bool = False) -> dict:
    """Makes the lipsync; returns what happened as a dict (status: written / would_write / own_lipsync /
    no_vocals / no_midi)."""
    song_folder = Path(song_folder)
    midi_path = Path(midi_path) if midi_path else song_folder / "notes.mid"
    output = Path(output) if output else song_folder / GENERATED_FILE_NAME
    result: dict = {"folder": str(song_folder), "path": str(output), "engine": engine}
    own = own_lipsync(output.parent) or own_lipsync(song_folder)
    if own is not None:
        result.update(status="own_lipsync", own=own.name)
        return result
    if not midi_path.exists():
        result["status"] = "no_midi"
        return result
    notes = lead_vocal_notes(midi_path)
    if not notes:
        result["status"] = "no_vocals"
        return result
    detected, why, scores = spanish.detect_language(notes, ini_language(song_folder))
    if language in ("es", "en"):
        detected, why = language, "elegido"
    syllables, word_count, known_count = phonemes.syllables_with_phonemes(notes, detected)
    result.update(language=detected, language_reason=why, scores=scores, words=word_count, known=known_count,
                  syllables=len(syllables), notes=len(notes), seconds=round(notes[-1].end, 2))
    if dry_run:
        result["status"] = "would_write"
        return result
    lipsync = build_lipsync(notes, detected, engine)
    data = milo.build_lipsync_milo(lipsync)
    unfinished = output.with_name(output.name + ".writing")
    unfinished.write_bytes(data)
    os.replace(unfinished, output)
    check = milo.read_lipsync(output)  # read back: the file must be a milo the reader understands
    if check is None or check.weights.shape[0] != lipsync.weights.shape[0]:
        raise RuntimeError("the written milo does not read back")
    result.update(status="written", frames=int(lipsync.weights.shape[0]), channels=len(check.names), bytes=len(data))
    return result
