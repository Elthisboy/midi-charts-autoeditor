---
title: "Muchas canciones a la vez"
description: "Analizar una colección y convertir karaokes por lotes."
---

## Analizar una carpeta de canciones

Sirve para ver qué falla en tu biblioteca. Está en la pantalla de inicio y en **IA → Analizar una carpeta de canciones…**.

1. Pulsa **Elegir carpeta…** y elige la carpeta de tus canciones. Analizar no cambia nada.
2. Espera a que termine. Puedes pararlo.
3. Mira la columna **Qué se puede mejorar** y filtra con **Ver**.
4. Marca las canciones.
5. Elige qué arreglar y pulsa **Arreglar…**.

### Qué puede arreglar

| Arreglo | Qué hace |
|---|---|
| Crear las dificultades que faltan desde Experto | Solo rellena las vacías |
| Buscar una carátula mejor | Busca en Deezer; se le envían artista, título y álbum |
| Completar song.ini | Título, artista y duración que falten |
| Poner Star Power donde no hay | Frases repartidas por la canción |
| Comprimir el audio `.wav` y `.flac` | A `.ogg`, comprobando la sincronía |
| Recomprimir audio de más de 224 kbps | Ocupa menos, pierde un poco de calidad |
| Aligerar carátulas pesadas | Máximo 1024 píxeles |
| Apartar los vídeos de fondo | La canción se juega igual |
| Apartar archivos que el juego no usa | Copias `.bak` y restos de otros programas |

Lo apartado no se borra: va a una carpeta que puedes abrir con **Ver lo apartado**. Bórrala tú cuando compruebes que todo va bien.

El audio de mala calidad no se puede recuperar: abre la canción con doble clic y [sustituye el audio](../audio/).

**Guardar la lista…** exporta el resultado a un archivo de tabla.

## Karaokes de UltraStar

**IA → Convertir karaokes de UltraStar en lote…** hace de cada karaoke una canción lista para YARG.

1. **Añadir carpeta con karaokes…** busca todas las canciones que haya dentro.
2. Mira la columna **Audio**. **Desmarcar las de audio malo** las quita de la cola, o usa **Otro audio…** para poner una copia mejor.
3. Elige la **Carpeta de destino**.
4. Decide si generar instrumentos (es lo que más tarda: varios minutos por canción).
5. Deja marcadas **Rejilla que sigue el pulso del audio** y **Ajustar la voz al audio** si tienes la [IA](../ia-instalar/).
6. Pulsa **Convertir todas**.

Haz una prueba con dos o tres antes de convertirlas todas. Puedes parar y seguir otro día: con **Saltar las que ya estén en el destino** no se repite el trabajo. Tu carpeta de UltraStar no se toca.
