---
title: "Many songs at once"
description: "Analyse a collection and convert karaoke files in batches."
---

## Analyse a folder of songs

It shows what is wrong in your library. Find it on the start screen and in **IA → Analizar una carpeta de canciones…** (Analyse a song folder).

1. Click **Elegir carpeta…** (Choose folder) and pick your songs folder. Analysing changes nothing.
2. Wait for it to finish. You can stop it.
3. Look at the **Qué se puede mejorar** (What can be improved) column and filter with **Ver** (Show).
4. Tick the songs.
5. Choose what to fix and click **Arreglar…** (Fix).

### What it can fix

| Fix | What it does |
|---|---|
| Create missing difficulties from Expert | Only fills empty ones |
| Find a better cover on the web | Searches Deezer; artist, title and album are sent to it |
| Complete song.ini | Missing title, artist and duration |
| Add Star Power where there is none | Phrases spread across the song |
| Compress `.wav` and `.flac` audio | To `.ogg`, checking sync |
| Re-compress audio above 224 kbps | Smaller, with a little quality lost |
| Lighten heavy covers | 1024 pixels at most |
| Set aside background videos | The song plays the same |
| Set aside files the game doesn't use | `.bak` copies and leftovers from other programs |

What is set aside is not deleted: it goes to a folder you can open with **Ver lo apartado** (See what was set aside). Delete it yourself once everything checks out.

Bad audio can't be recovered: double-click the song to open it and [replace the audio](../audio/).

**Guardar la lista…** (Save the list) exports the result to a spreadsheet file.

## UltraStar karaokes

**IA → Convertir karaokes de UltraStar en lote…** (Batch convert) turns each karaoke into a YARG-ready song.

1. **Añadir carpeta con karaokes…** (Add a karaoke folder) finds every song inside it.
2. Look at the **Audio** column. **Desmarcar las de audio malo** (Untick bad audio) removes them from the queue, or use **Otro audio…** (Other audio) to give a better copy.
3. Choose the **Carpeta de destino** (destination folder).
4. Decide whether to generate instruments (the slowest part: several minutes per song).
5. Keep **Rejilla que sigue el pulso del audio** (Grid follows the beat) and **Ajustar la voz al audio** (Align vocals to audio) ticked if you have the [AI](../ia-instalar/).
6. Click **Convertir todas** (Convert all).

Try two or three before converting them all. You can stop and continue another day: with **Saltar las que ya estén en el destino** (Skip songs already there), work isn't repeated. Your UltraStar folder isn't touched.
