---
title: "Generate instruments"
description: "Create a draft of drums, bass, guitar and keys."
---

Open **IA → Generar batería, bajo, guitarra y teclado con IA…** (Generate drums, bass, guitar and keys, `Ctrl+Shift+B`).

1. Tick the instruments.
2. Choose the engine for each one.
3. Click **Generar** (Generate).
4. Click **Importar al chart** (Import into the chart) and check the result.

## Engines

| Engine | Used for | Needs |
|---|---|---|
| Fretformer 3 | Guitar, bass and drums. Recommended for guitar and drums | Node.js and a download per instrument |
| Modelo propio (our own model) | Guitar, bass and drums. Recommended for bass | MERT download (≈ 380 MB) |
| STRUM and our own detector | An alternative for guitar, bass and drums | STRUM download |
| Basic Pitch | Keys | Included in the AI engine |

Fretformer 3 is a project by [Autochart](https://github.com/dvar0/autochart). *Built with Autochart.*

## What to expect

- Rhythm usually comes out better than exact colours, especially on guitar and bass.
- Keys are a sketch: long chords or strings can add too many notes.
- Tempo changes can throw the result off if the grid doesn't follow the song.

Start checking on Expert. When it's right, rebuild the other difficulties from the [instrument editor](../instrumentos/).
