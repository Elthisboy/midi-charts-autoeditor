# yarg-lipsync (vendored)

Source: https://github.com/Pharylon/yarg-lipsync — MIT licence (`LICENSE`, © 2026 Zachary).
Pinned commit: `6df1770d57d3f9bd4ea3104cf32e221e2647f75e` (after release v1.0.0, 2026-12-22).

| file | origin |
|---|---|
| `chart.py`, `milo.py`, `face.py` | `yarg_lipsync/` unchanged |
| `phonemes.py`, `rules.py` | `yarg_lipsync/`, small changes marked `MLE:` (dictionary from the `.gz`, language parameter) |
| `pronunciations.txt.gz` | `builder/Resources/` — the CMU Pronouncing Dictionary without stress marks; its licence is `cmudict-LICENSE.txt` |
| `mouth-network.weights` | `builder/Resources/` — the trained network (model `mouth-v2`) the release uses |
| `network.py` | MidiLyricEditor: numpy port of `builder/MouthNetwork.cs` (no torch needed) |
| `generate.py` | MidiLyricEditor: one song, chart only, never touches a song's own lipsync |
| `spanish.py` | MidiLyricEditor: Spanish spelling to phonemes, language detection |

Entry point for the editor: `tools/vocalai/lipsync_gen.py`. Only numpy and mido are needed.
