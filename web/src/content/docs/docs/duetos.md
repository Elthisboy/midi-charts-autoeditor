---
title: "Duetos"
description: "Dos cantantes, cada uno en su voz."
---

En un dueto, la voz principal (V0) lleva la letra completa, que es lo que canta un solo jugador. Cada cantante va además en su armonía: uno en V1 y el otro en V2.

## Con la IA

1. Abre **IA → Generar la voz con IA…**.
2. En **¿Qué voces hay en la canción?**, elige dueto.
3. Pega la letra y marca quién canta cada línea (abajo).
4. Genera, escucha e importa.

En un dueto de un hombre y una mujer, cada uno sale con su letra y su propio tono. La primera vez se descarga un modelo de 527 MB. Si cantan dos hombres o dos mujeres, o sus voces se parecen mucho, el resultado es peor.

## Marcar quién canta

Selecciona líneas y usa los botones, o escribe las marcas:

| Marca | Significado |
|---|---|
| `V1:` al inicio | La canta la primera persona |
| `V2:` al inicio | La canta la segunda |
| `V1+V2:` | Toda la línea a dos voces |
| `(texto)` | Solo la otra voz |
| `[texto]` | Las dos a la vez, cada una con su nota |
| `{texto}` | La otra voz lo canta encima de la principal |

Ejemplo:

```text
V1: Esta noche quiero verte
V2: Yo también te quiero ver
V1+V2: Y bailar hasta el amanecer
```

## Revisar el reparto

La ventana muestra quién canta cada palabra. Las líneas donde el detector no está seguro quedan señaladas: escúchalas. Si los cantantes salen al revés, usa **A ↔ B**. Si falla una línea, cambia su cantante en la lista **Quién canta cada línea**, antes de importar. No hace falta generar otra vez.

### Reconocer el resto por la voz

Desde la versión 1.22.0. Sirve sobre todo cuando cantan dos hombres o dos mujeres:

1. Corrige las líneas que estén mal y marca con **✓** las que estén bien. Hacen falta al menos tres de cada cantante, de un segundo o más, donde cante uno solo.
2. Pulsa **Reconocer el resto**. El programa compara la voz de las demás líneas con tus muestras.
3. Escucha algunas de las que han cambiado, que salen en cursiva.

Si las voces se parecen demasiado, hay muchas líneas dudosas o el reparto ya acertaba tus muestras, no cambia nada y te lo dice. **Reparto detectado** vuelve al reparto inicial. Las líneas que cantan los dos a la vez se marcan a mano con **AB**.

### Usar un karaoke o una letra con nombres

Desde la versión 1.22.0. Si alguien ya ha escrito quién canta cada parte, el programa puede usarlo como pista:

- **Karaoke UltraStar…**: elige un archivo `.txt` de dos cantantes (con `P1` y `P2`).
- **Pegar letra con nombres**: copia una letra que diga quién canta y pulsa el botón. Vale `[Verso 1: Ana]`, `Ana: …` o el nombre solo en una línea.
- **Buscar en el navegador**: abre una búsqueda en Google con el título y el artista, para que copies tú la letra.

Tu letra no cambia. El programa compara la pista con las voces de la canción y solo la aplica si encaja. Si es de otra versión, o el reparto ya coincidía, no cambia nada y te lo dice. **Reparto detectado** también deshace esto.

## Desde un enlace o de UltraStar

- En [Canciones desde un enlace](../desde-enlace/), la casilla **Dueto** se marca según los artistas. Cámbiala si no acierta.
- Desde la 1.22.0, en esos duetos el programa busca solo quién canta cada línea en [AMLL](https://github.com/amll-dev/amll-ttml-db). Usa lo que encuentra solo si encaja con las voces; si no, queda el reparto detectado. El **Registro** dice qué ha pasado. Tiene pocas canciones y casi ninguna en español. Se apaga con **Buscar quién canta en los duetos**.
- En [UltraStar](../ultrastar/), los archivos con dos cantantes se pueden repartir entre las armonías al importar.
