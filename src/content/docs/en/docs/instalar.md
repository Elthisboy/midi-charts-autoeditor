---
title: "Install"
description: "How to unzip and open the portable version on Windows."
---

The program is portable: there is no installer and you don't need .NET.

1. Download the `.zip` from the home page.
2. Unzip all of it into a folder you can write to, such as Documents.
3. Open `MidiChartsAutoEditor.exe`.

Don't run it from inside the `.zip`: it needs the files that come with it. The first start takes a few seconds longer.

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

## Update or remove

- **Update:** unzip the new version into another folder. To keep your settings, copy the `data` folder from the old one.
- **Remove:** delete the program folder. If you installed the AI, also delete `%LOCALAPPDATA%\MidiLyricEditor\ai`.
