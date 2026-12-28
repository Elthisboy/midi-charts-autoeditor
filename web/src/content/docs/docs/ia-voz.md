---
title: "Generar la voz"
description: "Convertir una letra y un audio en un borrador de notas de voz."
---

Abre **IA → Generar la voz con IA…** (`Ctrl+Shift+G`).

1. Pega la letra, con una línea por frase.
2. Elige español o inglés.
3. Pulsa **Generar**.
4. Escucha la vista previa. Si solo te sirve una parte, arrastra para elegir ese tramo.
5. Pulsa **Importar** y termina en el [editor de voces](../voces/).

## Antes de empezar

- La [IA instalada](../ia-instalar/).
- La canción abierta, con su audio.
- La letra de **esa** grabación.

Con una tarjeta NVIDIA tarda unos 20–60 segundos. Sin ella, bastante más.

**Generación rápida** (`Ctrl+Shift+Q`) hace los instrumentos y después abre esta ventana.

## Para que salga mejor

- Usa la letra exacta de esa grabación, con las repeticiones.
- Quita títulos como «Coro» o «Verso 2».
- Indica el rango del cantante si lo conoces: evita notas en la octava equivocada.
- Si la canción trae la voz en una pista separada, el resultado suele ser mejor.

## Ejemplo de letra

```text
// rango: Sol2-Do4
Caminando por la calle
Vi tu sombra al pasar (al pasar)
```

Cada línea es una frase. Lo que va entre paréntesis lo cantan los coros. La línea que empieza por `//` es una pista para la IA y no se canta.

Si la letra ya está en el chart y sus tiempos son buenos, marca **Usar los tiempos de la letra del .chart**: solo se detecta el tono.

## Importar por partes

- Elige qué voces importar: las demás conservan sus notas.
- Arrastra en la vista previa para importar solo un tramo.
- **Tono guía** hace sonar cada nota encima de la canción para comprobarla.
- Se puede deshacer.

## Qué revisar

- Los tonos: fallan más que el momento en que entra cada sílaba.
- El inicio de cada frase.
- Las notas con borde rojo: ahí no se oyó una voz clara.
- Las sílabas largas que cambian de tono.

## Armonías y duetos

En **¿Qué voces hay en la canción?** elige si canta una persona, si hay coros o si es un dueto. En la letra, pon los coros entre paréntesis; **Marcas ⓘ** explica las demás marcas.

Para los duetos hay una [guía propia](../duetos/). En un dueto de un hombre y una mujer, cada uno sale con su letra y su propio tono. La primera vez se descarga un modelo de 527 MB. Revisa quién canta cada frase: si falla, márcalo en la letra y genera otra vez. Si cantan dos hombres o dos mujeres, o sus voces se parecen mucho, el resultado es peor.

Las armonías fallan más que la voz principal: compáralas con la grabación y corrígelas en [Armonías](../armonias/).

## Aprender de tus correcciones

Si corriges y guardas la voz de varias canciones, **IA → Aprender de tus correcciones…** ajusta una copia del modelo en tu equipo. Tus correcciones no se envían.
