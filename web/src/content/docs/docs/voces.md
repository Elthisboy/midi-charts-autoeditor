---
title: "Editor de voces"
description: "Mover, crear y afinar sílabas en el piano roll, paso a paso."
---

Ábrelo con **Voces → Editor de voces (piano roll)…** o `Ctrl+M`. Cada bloque es una sílaba: su posición es el tiempo, su altura el tono y su largo la duración.

![Editor de voces con dos armonías en el piano roll](../../../assets/capturas/voces.png)

## Ver y elegir la voz

| Tecla | Voz |
|---|---|
| `1` | V0, voz principal |
| `2` | V1, armonía 1 |
| `3` | V2, armonía 2 |
| `4` | V3, armonía 3 |
| `5` | Las tres armonías juntas |

## Un método para corregir una voz

No intentes arreglarlo todo a la vez. Ve por pasadas:

1. **Letra:** que las palabras sean las que se cantan (`Ctrl+L`).
2. **Entradas:** que cada frase empiece a tiempo.
3. **Duraciones:** que las notas acaben cuando acaba la sílaba.
4. **Tonos:** que suban y bajen como la voz.
5. **Repaso:** [revisa las reglas](../revisar/) y escúchala entera.

Trabaja frase a frase: pon un bucle con `[` y `]`, o selecciona las notas y pulsa `L`.

## Editar

- **Mover:** arrastra la nota, o usa `←` `→` (un paso de rejilla) y `↑` `↓` (un semitono; con `Ctrl`, una octava).
- **Cambiar la duración:** arrastra su borde, o `Shift+←` y `Shift+→`.
- **Crear:** pulsa `N` y haz clic en un hueco; arrastra para darle duración.
- **Seleccionar varias:** pulsa `V` y arrastra un recuadro.
- **Escribir la sílaba:** doble clic o `Enter`. `Tab` pasa a la siguiente.
- **Dividir:** `X`. **Unir:** `J`. **Ajustar a la rejilla:** `Q`. **Duplicar:** `Ctrl+D`. **Borrar:** `Supr`.
- **Pasar a otra voz:** `Ctrl+1` a `Ctrl+4`.
- **Moverte por la vista:** pulsa `H`, o arrastra con el botón central. `Ctrl` + rueda hace zoom.

`G` ajusta las notas a la rejilla. `I` activa el imán, que las alinea con las de otra voz.

## Ayudas para afinar de oído

- **Velocidad:** escucha al 75 % o al 50 % sin que cambie el tono. Útil en letras rápidas.
- **Oír notas:** las notas suenan como un sintetizador encima de la canción. Si desentonan, el tono está mal.
- **Voz real:** dibuja detrás de las notas el tono que se canta. Pulsa **Detectar** (necesita la [IA](../ia-instalar/)).
- **Afinar:** pone las notas elegidas en el tono detectado. **Al canto** ajusta su principio y su final.
- **Onda** y **Metrónomo:** para ver dónde ataca la voz y comprobar el tempo.
- **Referencia:** carga otro `notes.mid` detrás para comparar.

La voz detectada también puede equivocarse, sobre todo con coros o efectos: decide con el oído.

## Frases

El juego solo muestra y puntúa lo que está dentro de una frase. En el menú **Frases** puedes crearlas, dividirlas, borrarlas o rehacerlas a partir de los silencios. Una frase suele ser un verso: corta donde el cantante respira.

## Símbolos de la letra

- `+` alarga la sílaba anterior sobre otra nota (para cuando cambia de tono).
- `#` marca una sílaba hablada: se puntúa el ritmo, no el tono.
- `^` es una sílaba hablada más permisiva.

## Limpiar

En el menú de limpieza puedes borrar notas de menos de 60 ms, unir los trozos pegados de una sílaba y alargar cada nota hasta la siguiente en huecos cortos. Son útiles después de importar o generar.

`F1` muestra todos los atajos.
