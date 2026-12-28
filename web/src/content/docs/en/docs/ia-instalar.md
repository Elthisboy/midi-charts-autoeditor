---
title: "Install the AI"
description: "Requirements, downloads and where the models are stored."
---

The AI is optional. You install all of it at once from **IA → Instalar la IA** (AI → Install the AI), or with the button on the start screen.

1. Open **IA → Instalar la IA**. What we recommend is already ticked.
2. Untick what you won't use; for example, Spanish lyrics.
3. Click **Instalar** (Install). You can keep using the editor meanwhile.

If something fails, it stays ticked: click **Reintentar lo que falló** (Retry what failed). **Parar** (Stop) keeps what was already finished.

You can also install just the engine from the generation windows, with **Instalar / actualizar el motor** (Install / update the engine). Any missing models are downloaded the first time they are used.

## What gets installed

| Part | What for |
|---|---|
| Engine | The base for everything else |
| Vocal and instrument models | Generating the drafts |
| YouTube downloader (yt-dlp and ffmpeg) | Songs from a link |

The window says what is installed, what is missing and how much space it takes. If it is your first time, keep the recommended choices.

## What you need

- An internet connection for the first install.
- About 25 GB free to install everything. It downloads about 12 GB; once installed, the engine takes about 8 GB and the models about 9 GB.
- Nothing else: the installer adds the Node.js that Fretformer 3 needs if you do not have it.
- An NVIDIA card is highly recommended. Without one it runs on the processor, much more slowly.

## Check that it works

1. Open **IA → Instalar la IA** again and click **Comprobar otra vez** (Check again): it should say everything is installed.
2. Open a short song and [generate the vocals](../ia-voz/).

If something fails, open the window's **Registro** (Log) and see [Troubleshooting](../problemas/#the-ai-doesnt-install).

## Where it is stored

In `%LOCALAPPDATA%\MidiChartsAutoEditor\ai`, outside the program folder. You need to install it on each computer.

## Where the song is processed

On your computer. The internet is used to download the components; your audio isn't sent to any server of ours.

## Model terms

Some models only allow non-commercial use. See [Licences and credits](../licencias/) before you use the result for anything paid.
