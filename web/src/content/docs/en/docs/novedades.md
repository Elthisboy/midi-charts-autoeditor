---
title: "Changelog"
description: "Changes in each published version."
---

## 1.22.2

- **Fixed:** opening a song from the recent ones, with **Open file** or by dragging its `.mid` showed “The song has no audio” even when it had some, or kept the previous song's audio. Now its own audio is always loaded.
- When there is no sound, the message says why: there is no audio in the folder, it is in `.opus`, it could not be loaded, or it is not clear that it belongs to that song.
- **3D view, fast notes:** notes close together in the same lane no longer blend or flicker. The nearest one is always seen whole, on drums too.
- **3D view, notes being hit:** while playing, each note gives off a flash and a ring in its colour. Long notes glow with sparks while they last, the kick lights up the width of the road, and with Star Power it is all cyan.

## 1.22.1

- **Fixed:** with the program in English, generating vocals with backing vocals, or creating a song from a link with **Harmonies** ticked, stopped with an error.
- A few texts that were still in Spanish in the English version.

## 1.22.0

- **In English or Spanish:** the program uses your computer's language. Change it in **File → General settings → Idioma / Language**.
- **New look:** graphite colours, clearer buttons and shorter texts. **View → Theme** also has a dark theme, **Dark**. The icon is new too.
- **Main window:** the lyrics read as phrases (syllables are one click away), each part has its own channel with volume, **Edit** and **Generate**, and the game view always stays on the right.
- **Start screen:** paste a YouTube or Spotify link right there. When the song is ready, **Open in the editor** opens it.
- **Export** shows the warnings first and takes you to each one. It never stops you from exporting.
- **Slides in the vocals:** where the voice moves from one pitch to another within a syllable, the game draws a line instead of a jump. In the vocal editor, **K** turns notes into a slide and **Shift+K** undoes it.
- **Octaves in the vocals:** the AI checks against the singing that no syllable ends an octave too high or too low, and **Check the vocals** points out such jumps in songs you already made.
- **Duets:** before importing you can check who sings each line, correct a few and press **Recognise the rest**. An UltraStar karaoke or lyrics with the singers' names also work as a hint.

## 1.21.2

- **Short tour:** when the program opens, five short steps explain how to go from an empty song to one ready to play. Tick **Do not show again** to stop it. It is always in **Help → Mini tour**.
- **Guide:** open this guide from **Help → User guide (web)** or from the start screen. The AI windows and the songs-from-a-link window have a **Guide** button that goes to their page.

## 1.21.1

- **Quick AI installer:** in **AI → Install the AI**, and on the start screen. It installs the engine, the vocal and instrument models and the YouTube downloader in one go, and shows what is installed, what is missing and how big it is.
- You can stop the installation and carry on another day, and retry only what failed.
- **You no longer need to install Node.js yourself** to use Fretformer 3: if you don't have it, the installer adds it.
- Stopping a download halfway no longer leaves a broken model.
- Turning off the update check at startup is no longer forgotten.

## 1.21.0

- **Duets between a man and a woman:** each one gets their own lyrics and pitch, even when they sing at once or answer each other. Check who sings each line. The first duet downloads a 527 MB model.
- **The program updates itself.** You can turn it off in **Help**. From an earlier version, install 1.21.0 by hand.
- **Songs from a link:** more lyrics are found, you are told when they are missing, and names come out clean. If YouTube refuses the download, the program updates yt-dlp and tries again.
- **Guitar:** the first chord of songs that start at once is no longer lost, and HOPO marks follow the game's rules.
- **Bass and drums:** more accurate.
- **Check a folder of songs:** it goes through the whole collection and fixes what you choose. It is on the start screen.
- **UltraStar and vocals:** the karaoke is placed over the voice in the audio, and each word fits its notes better.
- **Settings and AI** are now kept in folders called `MidiChartsAutoEditor`. They used to be called `MidiLyricEditor`. If you already had the AI, it stays where it is.
- **The AI is installed again** the first time, for security: about 2.8 GB. Downloaded models are checked with SHA-256.

## 1.20.3

- Our own AI models are included: instruments, vocals, harmonies and difficulties.
- The AI also generates [harmonies and duets](../ia-voz/).
- You can create [songs from a link](../primera-cancion/#from-a-link) on YouTube or Spotify.
- The program can learn from your vocal corrections.
- The training code is public.

## 1.20.2

- The source is public, under the AGPL-3.0 licence.
- GitHub builds the downloads from that source, and [you can check it](../instalar/).
- The program works the same as 1.20.1.

## 1.20.1

First public version.

- Editor for lyrics, vocal notes and up to three harmonies.
- Guitar, bass, drums and keys editor, with a 3D highway.
- UltraStar karaoke import, one by one or in batches.
- Optional AI for the first draft of vocals and instruments.
- Lip sync for YARG.
