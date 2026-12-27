---
title: "Instalar"
description: "Cómo descomprimir y abrir la versión portátil en Windows."
---

El programa es portátil: no tiene instalador ni necesita .NET.

1. Descarga el `.zip` desde la página principal.
2. Descomprímelo entero en una carpeta donde puedas escribir, por ejemplo en Documentos.
3. Abre `MidiChartsAutoEditor.exe`.

No lo ejecutes desde dentro del `.zip`: necesita los archivos que lo acompañan. La primera vez tarda unos segundos más.

## Aviso de Windows

El programa no está firmado, así que SmartScreen puede mostrar «Windows protegió su PC».

1. Comprueba que lo descargaste desde esta web.
2. Pulsa **Más información**.
3. Pulsa **Ejecutar de todas formas**.

## Comprobar la descarga

Cada versión se publica con su código SHA-256. En PowerShell, dentro de la carpeta de la descarga:

```powershell
Get-FileHash .\nombre-del-archivo.zip
```

El resultado debe coincidir con el de la página. Si no coincide, borra el archivo y descárgalo otra vez.

Desde la 1.20.2, GitHub compila cada versión a partir del [código público](https://github.com/Elthisboy/midi-charts-autoeditor). Con [GitHub CLI](https://cli.github.com/) puedes confirmar que tu archivo salió de ahí:

```powershell
gh attestation verify .\nombre-del-archivo.zip --repo Elthisboy/midi-charts-autoeditor
```

## Actualizar o quitar

- **Actualizar:** desde la 1.21.0 el programa se actualiza solo: descarga la versión nueva, comprueba su SHA-256 y la instala al cerrarlo. Tus ajustes se conservan. Desde una versión anterior, descomprime la versión nueva en otra carpeta. Para conservar los ajustes, copia la carpeta `data` de la anterior.
- **Quitar:** borra la carpeta del programa. Si instalaste la IA, borra también `%LOCALAPPDATA%\MidiChartsAutoEditor\ai`.
