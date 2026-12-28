---
title: "Instalar"
description: "Cómo descomprimir y abrir la versión portátil en Windows."
---

El programa es portátil: no tiene instalador ni necesita .NET.

1. Descarga el `.zip` desde la página principal.
2. Descomprímelo entero en una carpeta donde puedas escribir, por ejemplo en Documentos.
3. Abre `MidiChartsAutoEditor.exe`.

No lo ejecutes desde dentro del `.zip`: necesita los archivos que lo acompañan. La primera vez tarda unos segundos más.

Evita carpetas protegidas como `C:\Archivos de programa`: el programa necesita escribir en su carpeta para guardar los ajustes y actualizarse.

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

## La primera vez que lo abres

1. Sale el **Mini recorrido**: cinco pasos cortos. Marca **No volver a mostrar** si no lo quieres ver más.
2. En la pantalla de inicio eliges cómo empezar: abrir una carpeta, un audio, un enlace o una colección.
3. Si vas a usar la IA, pulsa **Instalar la IA**. Puedes hacerlo más tarde; mira [Instalar la IA](../ia-instalar/).

Si el texto se ve pequeño o grande, cambia **Vista → Escala de la interfaz**.

## Actualizar o quitar

- **Actualizar:** desde la 1.21.0 el programa se actualiza solo: descarga la versión nueva, comprueba su SHA-256 y la instala al cerrarlo. Arriba aparece un aviso con **Reiniciar y actualizar** y **Ver novedades**. También puedes buscarla con **Ayuda → Buscar actualizaciones**, o desactivar **Buscar actualizaciones al iniciar**. Tus ajustes se conservan. Desde una versión anterior, descomprime la versión nueva en otra carpeta. Para conservar los ajustes, copia la carpeta `data` de la anterior.
- **Quitar:** borra la carpeta del programa. Si instalaste la IA, borra también `%LOCALAPPDATA%\MidiChartsAutoEditor\ai`.
