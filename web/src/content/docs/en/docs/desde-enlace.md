---
title: "Songs from a link"
description: "Create songs from YouTube or Spotify, one by one or as a list."
---

Paste a link and the program downloads the audio, finds the lyrics and cover, and creates the song with vocals and instruments.

Only download music you have the right to use, and follow the terms of each service.

## Before you start

You need the [AI installed](../ia-instalar/), which includes the downloader (yt-dlp and ffmpeg). From the window itself you can click **Instalar todo…** (Install everything), or **Instalar el descargador** (Install the downloader) if that is all you are missing.

## Step by step

Open **Archivo → Nueva canción desde YouTube o Spotify…** (New song from YouTube or Spotify).

### 1. Links

1. Paste one link per line. YouTube and YouTube Music videos and playlists work, and Spotify songs, albums and playlists.
2. Click **Buscar canciones** (Find songs). Each song appears in the list.

Only the names are read from Spotify: the audio is searched on YouTube. Check that the duration matches, in case it is another version (live, remix or a video with an intro).

### 2. Review each song

- **Artist and title:** correct them if they came out wrong. Finding the lyrics depends on them.
- **Lyrics:** if empty, they are looked up on LRCLIB when the song is created. **Buscar la letra** (Find lyrics) fetches them now. You can also paste them, one line per phrase.
- **Dueto** (Duet): tick it if two people sing. See [Duets](../duetos/).
- **Solo instrumentos** (Instruments only): creates the song without vocals or karaoke.

If no lyrics are found anywhere, the program tells you. Paste them before creating the song.

### 3. Choose what to create

1. Choose the **Carpeta de destino** (destination folder), for example the game's song folder.
2. Tick the lead vocals and the instruments you want.
3. **Armonías (experimental)** (Harmonies): looks for backing vocals. It is not very accurate yet and takes 1–2 extra minutes per song.
4. Keep **Saltar las que ya estén en el destino** (Skip songs already there) if you are going to repeat a list.
5. Type your **Charter** name.
6. Click **Crear canciones** (Create songs).

**Parar** (Stop) lets you continue another day.

## Afterwards

Each song is a **draft**. Open it and follow [Your first song](../primera-cancion/) from step 2: listen, fix, check and play it.

## If something fails

- **YouTube rejects the download:** the program updates yt-dlp and tries again.
- **Lyrics are out of sync:** the audio is a different version from the lyrics. Use **Voces → Desplazar voz en el tiempo…** (Shift voice in time).
- **Wrong song:** paste the direct link to the right video.
