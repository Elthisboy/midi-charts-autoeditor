---
title: "Problemas frecuentes"
description: "Soluciones a los fallos más comunes al abrir, escuchar o generar."
---

## El programa no abre

- Comprueba que descomprimiste toda la carpeta.
- Si Windows lo bloqueó, mira [Aviso de Windows](../instalar/#aviso-de-windows).
- Prueba en una carpeta donde tengas permiso de escritura.

## La canción no suena

- Mira **Audio → Dispositivo de salida**.
- Abre el **Mezclador de pistas** (`Ctrl+Shift+M`) y revisa si algo está silenciado.
- Si el audio es `.opus`, el programa ofrece convertirlo a `.ogg`. Para eso hace falta el motor de IA.

## La letra o las notas van desfasadas

- Si toda la voz va igual de adelantada o atrasada, usa **Voces → Desplazar voz en el tiempo…** (`Ctrl+Shift+D`).
- Si el desfase cambia a lo largo de la canción, usa **Audio → Re-sincronizar el chart con el audio…**.

## La IA no se instala

- Comprueba la conexión y el espacio libre: solo la base ocupa unos 8 GB.
- Abre **IA → Instalar la IA** y vuelve a pulsar el botón: solo instala lo que falta.
- Si Fretformer 3 dice que le falta Node.js, márcalo en **IA → Instalar la IA**: lo pone el instalador.

## La voz generada sale mal

- Comprueba que la letra es la de esa grabación, con las repeticiones.
- Indica el idioma y el rango del cantante.
- Genera otra vez solo el tramo que falla. Mira [Generar la voz](../ia-voz/).

## La IA tarda muchísimo

Sin tarjeta NVIDIA trabaja con el procesador. Prueba con canciones de una en una.

## El juego no muestra la canción o algo de ella

- Vuelve a buscar canciones en el juego.
- Exporta sin el `notes.chart` original.
- Si faltan V2 o V3, usa **Ajustar frases de V1 para que el juego muestre V2 y V3**.
- Si el juego se queja de archivos sueltos, usa **Ayuda → Limpiar subcarpetas del editor en una biblioteca…**.

## Quiero deshacer algo ya guardado

Abre **Archivo → Versiones guardadas…**, elige una copia y pulsa **Restaurar la seleccionada**.

## Dónde está el registro

En **Ayuda → Abrir carpeta de registros**. Antes de compartir un registro, quita las rutas y los nombres que no quieras hacer públicos.
