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

## Actualizar o quitar

- **Actualizar:** descomprime la versión nueva en otra carpeta. Para conservar los ajustes, copia la carpeta `data` de la anterior.
- **Quitar:** borra la carpeta del programa. Si instalaste la IA, borra también `%LOCALAPPDATA%\MidiLyricEditor\ai`.
