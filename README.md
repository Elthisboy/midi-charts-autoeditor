<p align="center"><img src="web/src/assets/icono.png" width="88" alt=""></p>
<h1 align="center">Midi Charts AutoEditor</h1>
<p align="center">
  Editor de letras, voces e instrumentos para YARG y Clone Hero. Gratis, para Windows, en español e inglés.<br>
  <a href="../../releases/latest"><b>Descargar</b></a> · <a href="https://elthisboy.github.io/midi-charts-autoeditor/">Web y documentación</a> · <a href="#english">English</a>
</p>

![Ventana principal con la letra, las notas de voz, la autopista 3D y un canal por instrumento](web/src/assets/capturas/principal.png)

- **Voz y letra** en un piano roll, con hasta tres armonías.
- **Guitarra, bajo, batería y teclado**, con autopista en 3D.
- **Audio:** cambia la grabación, recórtala o vuelve a sincronizarla.
- **UltraStar:** convierte karaokes, de uno en uno o por lotes.
- **IA opcional** en tu propio equipo para el primer borrador, con modelos propios incluidos. Se equivoca: repasa el resultado.
- **Desde un enlace** de YouTube o Spotify: baja el audio de YouTube y prepara la canción. Úsalo solo con música que tengas derecho a usar.

## Descargar

Baja el `.zip` de [Releases](../../releases/latest), descomprímelo entero y abre `MidiChartsAutoEditor.exe`. Para Windows de 64 bits; no hace falta instalar .NET. Descárgalo solo desde aquí.

El programa no está firmado, así que Windows puede mostrar «Windows protegió su PC»: pulsa **Más información → Ejecutar de todas formas**.

### Comprobar la descarga

Desde la 1.20.2, GitHub compila cada versión a partir del código de este repositorio. Con [GitHub CLI](https://cli.github.com/) puedes confirmar que tu archivo salió de aquí:

    gh attestation verify MidiChartsAutoEditor-1.22.1-win64.zip --repo Elthisboy/midi-charts-autoeditor

También puedes comparar su SHA-256 (`Get-FileHash` en PowerShell) con el archivo `.sha256` de la misma versión.

## Compilar

Con Windows y el SDK de .NET 8:

    dotnet build MidiLyricEditor.sln
    powershell -ExecutionPolicy Bypass -File tools\build-public.ps1

`MidiLyricEditor/` es el programa, `tools/vocalai/` la IA (Python), `tools/train/` el entrenamiento de los modelos y `web/` la página. El repositorio no incluye canciones, audio, letras ni charts. MuScriptor, que el código menciona, no está en esta edición.

## Licencia

[AGPL-3.0](LICENSE), con las condiciones de [NOTICE](NOTICE): puedes usar, estudiar, modificar y compartir el programa. Si publicas una versión modificada, publica también su código con esta misma licencia, conserva la autoría y usa otro nombre e icono. Los modelos propios tienen otra licencia, [CC BY-NC 4.0](LICENSE-MODELS.md): no permite uso comercial. Los componentes de terceros están en [AVISOS-TERCEROS.txt](tools/public/AVISOS-TERCEROS.txt).

Fretformer 3, un motor opcional de guitarra, bajo y batería: Built with [Autochart](https://github.com/dvar0/autochart).

Proyecto independiente, no afiliado a YARG, Clone Hero ni Autochart.

[Invítame un café](https://ko-fi.com/elthisboy), si te sirve. Es opcional.

## English

A free Windows editor of lyrics, vocals and instruments for YARG and Clone Hero. The program is in English and Spanish. [Download the latest version](../../releases/latest), unzip the whole folder and open `MidiChartsAutoEditor.exe`. [Documentation in English](https://elthisboy.github.io/midi-charts-autoeditor/en/docs/introduccion/).

From 1.20.2 on, GitHub builds every release from this source, and you can check it with the `gh attestation verify` command above. Licensed under [AGPL-3.0](LICENSE) with the terms in [NOTICE](NOTICE): modified versions must publish their source, keep the authorship and use another name and icon. The included AI models are [CC BY-NC 4.0](LICENSE-MODELS.md), non-commercial. The repository holds no songs, audio, lyrics or charts.
