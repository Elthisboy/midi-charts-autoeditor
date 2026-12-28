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

La ventana muestra quién canta cada palabra. Las líneas donde el detector no está seguro quedan señaladas: escúchalas. Si los cantantes salen al revés, usa **A ↔ B**. Si falla una línea, márcala y genera otra vez.

## Desde un enlace o de UltraStar

- En [Canciones desde un enlace](../desde-enlace/), la casilla **Dueto** se marca según los artistas. Cámbiala si no acierta.
- En [UltraStar](../ultrastar/), los archivos con dos cantantes se pueden repartir entre las armonías al importar.
