---
title: "Import from UltraStar"
description: "Turn UltraStar and WorldParty karaoke files into vocals for the game."
---

An UltraStar karaoke is a `.txt` with the lyrics syllable by syllable, their pitches and lines. The program turns it into notes, phrases and Star Power.

## One song

1. Open the song that will get the vocals (or create it from its audio).
2. Choose **Voces → Importar una voz → Desde UltraStar / WorldParty (.txt)…** (`Ctrl+Shift+U`).
3. Choose the `.txt` and the target voice.
4. Sync it (below).
5. Choose what to bring and click **Importar** (Import).

### Sync with your audio

The karaoke's timing matches the audio in its folder. If yours is another version:

- **Estimar con el audio de la voz** (Estimate from the voice audio) finds the offset.
- Or put the cursor where singing starts and click **Primera nota → cursor del audio** (First note → cursor).
- Fine-tune with `±10`, `±100` ms or `±1 s`.

If the melody sits in another octave, use **−12** or **+12**.

### What to bring

- **One phrase per karaoke line**, to keep its lines.
- Rap notes become spoken syllables (`#`).
- Golden notes become Star Power.
- You can stretch notes that are too short and move the melody into singable range.

## Many songs

Use **IA → Convertir karaokes de UltraStar en lote…** (Batch convert). It is explained in [Many songs at once](../varias-canciones/#ultrastar-karaokes).

## After importing

Listen in the [vocal editor](../voces/) and run the [check](../revisar/). Many karaoke files are made by fans: some syllables may be off.
