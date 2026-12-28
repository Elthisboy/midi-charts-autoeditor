---
title: "Generar instrumentos"
description: "Crear un borrador de batería, bajo, guitarra y teclado."
---

Abre **IA → Generar batería, bajo, guitarra y teclado con IA…** (`Ctrl+Shift+B`).

1. Marca los instrumentos.
2. Elige el motor de cada uno.
3. Pulsa **Generar**.
4. Pulsa **Importar al chart** y revisa el resultado.

## Antes de empezar

La canción debe tener el audio y una rejilla que siga el ritmo. Con Fretformer 3 necesitas además Node.js, que pone el [instalador](../ia-instalar/).

## Opciones útiles

- **Guitarra arcade:** como en Guitar Hero, la guitarra toca lo que suene cuando la guitarra real calla, para no dejar compases vacíos.
- **Solos:** escribe los tramos en minutos:segundos, separados por comas.
- **Entender la canción:** lee la estructura para que los riffs repetidos salgan igual.
- **Dejar las secciones en el chart:** para el modo práctica.
- **Star Power y fills de batería:** los reparte solo.
- **Slides como cadenas de HOPO:** viene apagado porque añade algunas notas que no están.

Si una pista tiene notas pero no Expert, puedes hacer Expert alrededor de lo que ya hay. Sin marcar esa opción, **se reemplaza la pista entera**.

## Motores

| Motor | Para qué | Necesita |
|---|---|---|
| Fretformer 3 | Guitarra, bajo y batería. Recomendado en guitarra y batería | Se descarga aparte |
| Modelo propio | Guitarra, bajo y batería. Recomendado en bajo | Descarga de MERT (≈ 380 MB) |
| STRUM y detector propio | Alternativa para guitarra, bajo y batería | Descarga de STRUM |
| Basic Pitch | Teclado | Incluido en el motor de IA |

Fretformer 3 es un proyecto de [Autochart](https://github.com/dvar0/autochart). *Built with Autochart.*

## Qué esperar

- El ritmo suele salir mejor que los colores exactos, sobre todo en guitarra y bajo.
- El teclado es un boceto: con acordes largos o cuerdas puede poner notas de más.
- Los cambios de tempo pueden descolocar el resultado si la rejilla no sigue la canción.

Empieza la revisión por Expert. Cuando esté bien, rehaz las otras dificultades desde el [editor de instrumentos](../instrumentos/).
