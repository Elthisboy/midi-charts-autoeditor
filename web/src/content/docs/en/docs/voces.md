---
title: "Vocal editor"
description: "Move, create and tune syllables in the piano roll, step by step."
---

Open it with **Voces → Editor de voces (piano roll)…** or `Ctrl+M`. Each block is a syllable: its position is the time, its height the pitch and its length the duration.

![Vocal editor with two harmonies in the piano roll](../../../../assets/capturas/voces.png)

## See and choose the voice

| Key | Voice |
|---|---|
| `1` | V0, lead vocals |
| `2` | V1, harmony 1 |
| `3` | V2, harmony 2 |
| `4` | V3, harmony 3 |
| `5` | All three harmonies together |

## A method for fixing a voice

Don't try to fix everything at once. Work in passes:

1. **Lyrics:** the words are the ones being sung (`Ctrl+L`).
2. **Entries:** each phrase starts on time.
3. **Lengths:** notes end when the syllable ends.
4. **Pitches:** they rise and fall like the voice.
5. **Review:** [check the rules](../revisar/) and listen to it all.

Work phrase by phrase: set a loop with `[` and `]`, or select the notes and press `L`.

## Edit

- **Move:** drag the note, or use `←` `→` (one grid step) and `↑` `↓` (one semitone; with `Ctrl`, one octave).
- **Change the length:** drag its edge, or `Shift+←` and `Shift+→`.
- **Create:** press `N` and click an empty spot; drag to give it a length.
- **Select several:** press `V` and drag a box.
- **Type the syllable:** double-click or `Enter`. `Tab` moves to the next one.
- **Split:** `X`. **Join:** `J`. **Snap to grid:** `Q`. **Duplicate:** `Ctrl+D`. **Delete:** `Del`.
- **Move to another voice:** `Ctrl+1` to `Ctrl+4`.
- **Move around the view:** press `H`, or drag with the middle button. `Ctrl` + wheel zooms.

`G` snaps notes to the grid. `I` turns on the magnet, which lines them up with notes in another voice.

## Help for tuning by ear

- **Velocidad** (Speed): listen at 75 % or 50 % without changing pitch. Good for fast lyrics.
- **Oír notas** (Hear notes): notes play as a synth over the song. If they clash, the pitch is wrong.
- **Voz real** (Real voice): draws the sung pitch behind the notes. Click **Detectar** (Detect; needs the [AI](../ia-instalar/)).
- **Afinar** (Tune) sets selected notes to the detected pitch. **Al canto** (To the singing) adjusts their start and end.
- **Onda** (Waveform) and **Metrónomo** (Metronome): see where the voice attacks and check the tempo.
- **Referencia** (Reference): load another `notes.mid` behind to compare.

The detected voice can be wrong too, especially with backing vocals or effects: trust your ears.

## Phrases

The game only shows and scores what is inside a phrase. The **Frases** (Phrases) menu lets you create, split, delete or rebuild them from the silences. A phrase is usually one line of the song: cut where the singer breathes.

## Lyric symbols

- `+` stretches the previous syllable over another note (when the pitch changes).
- `#` marks a spoken syllable: rhythm is scored, pitch is not.
- `^` is a more lenient spoken syllable.

## Clean up

The clean-up menu can delete notes under 60 ms, join stuck pieces of a syllable and stretch each note to the next across short gaps. They are handy after importing or generating.

`F1` shows every shortcut.
