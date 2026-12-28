---
title: "Install"
description: "How to unzip and open the portable version on Windows."
---

The program is portable: there is no installer and you don't need .NET.

1. Download the `.zip` from the home page.
2. Unzip all of it into a folder you can write to, such as Documents.
3. Open `MidiChartsAutoEditor.exe`.

Don't run it from inside the `.zip`: it needs the files that come with it. The first start takes a few seconds longer.

Avoid protected folders such as `C:\Program Files`: the program needs to write in its own folder to save settings and update itself.

## Windows warning

The program isn't signed, so SmartScreen may say "Windows protected your PC".

1. Check that you downloaded it from this website.
2. Click **More info**.
3. Click **Run anyway**.

## Check the download

Each version is published with its SHA-256 code. In PowerShell, inside the download folder:

```powershell
Get-FileHash .\file-name.zip
```

The result must match the one on the page. If it doesn't, delete the file and download it again.

Since 1.20.2, GitHub builds every version from the [public source](https://github.com/Elthisboy/midi-charts-autoeditor). With [GitHub CLI](https://cli.github.com/) you can confirm your file came from there:

```powershell
gh attestation verify .\file-name.zip --repo Elthisboy/midi-charts-autoeditor
```

## The first time you open it

1. The **Mini recorrido** (quick tour) appears: five short steps. Tick **No volver a mostrar** (Don't show again) if you don't want it any more.
2. On the start screen, choose how to begin: open a folder, an audio file, a link or a collection.
3. If you are going to use the AI, click **Instalar la IA** (Install the AI). You can do it later; see [Install the AI](../ia-instalar/).

If the text looks too small or too big, change **Vista → Escala de la interfaz** (View → Interface scale).

## Update or remove

- **Update:** since 1.21.0 the program updates itself: it downloads the new version, checks its SHA-256 and installs it when you close it. A notice appears at the top with **Reiniciar y actualizar** (Restart and update) and **Ver novedades** (What's new). You can also check with **Ayuda → Buscar actualizaciones** (Check for updates), or turn off **Buscar actualizaciones al iniciar** (Check at startup). Your settings are kept. From an earlier version, unzip the new version into another folder. To keep your settings, copy the `data` folder from the old one.
- **Remove:** delete the program folder. If you installed the AI, also delete `%LOCALAPPDATA%\MidiChartsAutoEditor\ai`.
