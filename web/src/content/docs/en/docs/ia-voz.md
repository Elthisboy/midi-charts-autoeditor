---
title: "Generate the vocals"
description: "Turn lyrics and audio into a draft of vocal notes."
---

Open **IA → Generar la voz con IA…** (Generate vocals with AI, `Ctrl+Shift+G`).

1. Paste the lyrics, one line per phrase.
2. Choose Spanish or English.
3. Click **Generar** (Generate).
4. Listen to the preview. If only part of it is useful, drag to select that stretch.
5. Click **Importar** (Import) and finish in the [vocal editor](../voces/).

## Before you start

- The [AI installed](../ia-instalar/).
- The song open, with its audio.
- The lyrics of **that** recording.

With an NVIDIA card it takes about 20–60 seconds. Without one, much longer.

**Generación rápida** (Quick generation, `Ctrl+Shift+Q`) makes the instruments and then opens this window.

## For a better result

- Use the exact lyrics of that recording, repeats included.
- Remove headings such as "Chorus" or "Verse 2".
- Give the singer's range if you know it: that avoids notes in the wrong octave.
- If the song has the vocals on a separate track, the result is usually better.

## Lyrics example

```text
// rango: G2-C4
Walking down the street
I saw your shadow pass (pass)
```

Each line is a phrase. Text in brackets is sung by the backing vocals. A line starting with `//` is a hint for the AI and isn't sung; `rango` means range.

If the lyrics are already in the chart with good timing, tick **Usar los tiempos de la letra del .chart** (Use the chart's lyric timing): only the pitch is detected.

## Import in parts

- Choose which voices to import: the others keep their notes.
- Drag on the preview to import just one stretch.
- **Tono guía** (Guide tone) plays each note over the song so you can check it.
- It can be undone.

## What to check

- The pitches: they go wrong more often than the timing of each syllable.
- The start of each phrase.
- Notes with a red border: no clear voice was heard there.
- Long syllables that change pitch.

## Harmonies and duets

Under **¿Qué voces hay en la canción?** (Which voices are in the song?) choose one singer, backing vocals or a duet. In the lyrics, put backing vocals in brackets; **Marcas ⓘ** (Marks) explains the other marks.

Duets have their [own guide](../duetos/). In a duet between a man and a woman, each one gets their own lyrics and pitch. The first time, a 527 MB model is downloaded. Check who sings each line: if it is wrong, mark it in the lyrics and generate again. With two men, two women or very similar voices, the result is worse.

Harmonies go wrong more often than the lead: compare them with the recording and fix them in [Harmonies](../armonias/).

## Learning from your corrections

If you correct and save the vocals of several songs, **IA → Aprender de tus correcciones…** (Learn from your corrections) tunes a copy of the model on your computer. Your corrections aren't sent anywhere.
