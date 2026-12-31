---
title: "Canciones desde un enlace"
description: "Crear canciones desde YouTube o Spotify, de una en una o en lista."
---

Pegas un enlace y el programa descarga el audio, busca la letra y la carátula y crea la canción con voces e instrumentos.

Descarga solo música que tengas derecho a usar, y respeta las condiciones de cada servicio.

## Antes de empezar

Necesitas la [IA instalada](../ia-instalar/), que incluye el descargador (yt-dlp y ffmpeg). Desde la propia ventana puedes pulsar **Instalar todo…**, o **Instalar el descargador** si solo te falta eso.

## Paso a paso

Abre **Archivo → Nueva canción desde YouTube o Spotify…**.

### 1. Enlaces

1. Pega un enlace por línea. Valen vídeos y listas de YouTube y YouTube Music, y canciones, álbumes o listas de Spotify.
2. Pulsa **Buscar canciones**. Cada canción aparece en la lista.

De Spotify solo se leen los nombres: el audio se busca en YouTube. Mira que la duración coincida, por si es otra versión (en directo, remix o videoclip con intro).

### 2. Revisa cada canción

- **Artista y título:** corrígelos si vienen mal. De ellos depende encontrar la letra.
- **Letra:** si está vacía, se busca sola en LRCLIB al crear la canción. **Buscar la letra** la trae ahora. También puedes pegarla tú, una línea por frase.
- **Dueto:** márcalo si cantan dos personas. Mira [Duetos](../duetos/).
- **Buscar quién canta en los duetos** (desde la 1.22.0, en las opciones de abajo): consulta [AMLL](https://github.com/amll-dev/amll-ttml-db), una colección libre de letras. Tiene pocas canciones y casi ninguna en español.
- **Solo instrumentos:** crea la canción sin voces ni karaoke.

Si no hay letra en ningún sitio, el programa avisa. Pégala antes de crear la canción.

### 3. Elige qué crear

1. Elige la **Carpeta de destino**, por ejemplo la carpeta de canciones del juego.
2. Marca la voz principal y los instrumentos que quieras.
3. **Armonías (experimental):** busca los coros. Acierta poco todavía y tarda 1–2 minutos más por canción.
4. Deja **Saltar las que ya estén en el destino** si vas a repetir una lista.
5. Escribe tu nombre de **Charter**.
6. Pulsa **Crear canciones**.

Con **Parar** puedes cortar y seguir otro día.

## Después

Cada canción es un **borrador**. Ábrela y sigue [Tu primera canción](../primera-cancion/) desde el paso 2: escúchala, corrige, revisa y pruébala en el juego.

## Si algo falla

- **YouTube rechaza la descarga:** el programa actualiza yt-dlp y lo intenta otra vez.
- **La letra va desfasada:** el audio es otra versión que la de la letra. Usa **Voces → Desplazar voz en el tiempo…**.
- **No es la canción:** pega el enlace directo del vídeo correcto.
