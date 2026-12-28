---
title: "Generate instruments"
description: "Create a draft of drums, bass, guitar and keys."
---

Open **IA → Generar batería, bajo, guitarra y teclado con IA…** (Generate drums, bass, guitar and keys, `Ctrl+Shift+B`).

1. Tick the instruments.
2. Choose the engine for each one.
3. Click **Generar** (Generate).
4. Click **Importar al chart** (Import into the chart) and check the result.

## Before you start

The song needs its audio and a grid that follows the beat. Fretformer 3 also needs Node.js, which the [installer](../ia-instalar/) adds.

## Useful options

- **Guitarra arcade** (Arcade guitar): as in Guitar Hero, the guitar plays whatever is sounding when the real guitar stops, so there are no empty bars.
- **Solos:** type the stretches as minutes:seconds, separated by commas.
- **Entender la canción** (Understand the song): reads the structure so repeated riffs come out the same.
- **Dejar las secciones en el chart** (Keep sections): for practice mode.
- **Star Power y fills de batería:** spreads them for you.
- **Slides como cadenas de HOPO** (Slides as HOPO chains): off by default because it adds some notes that aren't there.

If a track has notes but no Expert, you can build Expert around what is there. Without that option, **the whole track is replaced**.

## Engines

| Engine | Used for | Needs |
|---|---|---|
| Fretformer 3 | Guitar, bass and drums. Recommended for guitar and drums | Downloaded separately |
| Modelo propio (our own model) | Guitar, bass and drums. Recommended for bass | MERT download (≈ 380 MB) |
| STRUM and our own detector | An alternative for guitar, bass and drums | STRUM download |
| Basic Pitch | Keys | Included in the AI engine |

Fretformer 3 is a project by [Autochart](https://github.com/dvar0/autochart). *Built with Autochart.*

## What to expect

- Rhythm usually comes out better than exact colours, especially on guitar and bass.
- Keys are a sketch: long chords or strings can add too many notes.
- Tempo changes can throw the result off if the grid doesn't follow the song.

Start checking on Expert. When it's right, rebuild the other difficulties from the [instrument editor](../instrumentos/).
