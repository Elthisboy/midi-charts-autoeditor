---
title: "Troubleshooting"
description: "Fixes for common problems when opening, playing or generating."
---

## The program doesn't open

- Check that you unzipped the whole folder.
- If Windows blocked it, see [Windows warning](../instalar/#windows-warning).
- Try a folder where you have write permission.

## The song makes no sound

- Look at **Audio → Dispositivo de salida** (Output device).
- Open the **Mezclador de pistas** (track mixer, `Ctrl+Shift+M`) and see whether something is muted.
- If the audio is `.opus`, the program offers to convert it to `.ogg`. That needs the AI engine.

## Lyrics or notes are out of sync

- If the whole voice is early or late by the same amount, use **Voces → Desplazar voz en el tiempo…** (Shift voice in time, `Ctrl+Shift+D`).
- If the offset changes during the song, use **Audio → Re-sincronizar el chart con el audio…** (Resync the chart).

## The AI doesn't install

- Check your connection and free space: the base alone takes about 8 GB.
- Open **IA → Instalar la IA** (AI → Install the AI) and click the button again: it only installs what is missing.
- If Fretformer 3 says Node.js is missing, tick it in **IA → Instalar la IA**: the installer adds it.

## The generated vocals are wrong

- Check that the lyrics belong to that recording, repeats included.
- Give the language and the singer's range.
- Generate again just the stretch that fails. See [Generate the vocals](../ia-voz/).

## The AI is very slow

Without an NVIDIA card it runs on the processor. Do songs one at a time.

## The game doesn't show the song, or part of it

- Scan for songs again in the game.
- Export without the original `notes.chart`.
- If V2 or V3 are missing, use **Ajustar frases de V1 para que el juego muestre V2 y V3**.
- If the game complains about loose files, use **Ayuda → Limpiar subcarpetas del editor en una biblioteca…** (Clean editor subfolders).

## I want to undo something I already saved

Open **Archivo → Versiones guardadas…**, pick a copy and click **Restaurar la seleccionada** (Restore selected).

## Where the log is

In **Ayuda → Abrir carpeta de registros** (Help → Open log folder). Before you share a log, remove any paths and names you don't want to make public.
