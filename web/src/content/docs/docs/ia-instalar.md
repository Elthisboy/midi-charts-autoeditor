---
title: "Instalar la IA"
description: "Requisitos, descargas y dónde se guardan los modelos."
---

La IA es opcional. Se instala toda de una vez desde **IA → Instalar la IA**, o con el botón de la pantalla de inicio.

1. Abre **IA → Instalar la IA**. Lo recomendado ya está marcado.
2. Quita lo que no vayas a usar; por ejemplo, la letra en inglés.
3. Pulsa **Instalar**. Puedes seguir usando el editor mientras tanto.

Si algo falla, queda marcado: pulsa **Reintentar lo que falló**. Con **Parar** se conserva lo que ya estaba terminado.

También puedes instalar solo el motor desde las ventanas de generación, con **Instalar / actualizar el motor**. Los modelos que falten se descargan la primera vez que se usan.

## Qué se instala

| Parte | Para qué |
|---|---|
| Motor | La base de todo lo demás |
| Modelos de voz e instrumentos | Generar los borradores |
| Descargador de YouTube (yt-dlp y ffmpeg) | Canciones desde un enlace |

La ventana dice qué está puesto, qué falta y cuánto ocupa. Si es la primera vez, deja lo recomendado.

## Qué necesitas

- Conexión a internet para la primera instalación.
- Unos 25 GB libres para instalarlo todo. Se descargan unos 12 GB; el motor ya instalado ocupa unos 8 GB y los modelos, unos 9 GB.
- Nada más: el Node.js que necesita Fretformer 3 lo pone el instalador si no lo tienes.
- Una tarjeta NVIDIA es muy recomendable. Sin ella funciona con el procesador, bastante más despacio.

## Comprobar que funciona

1. Vuelve a abrir **IA → Instalar la IA** y pulsa **Comprobar otra vez**: debe decir que todo está instalado.
2. Abre una canción corta y [genera la voz](../ia-voz/).

Si algo falla, abre el **Registro** de la ventana y mira [Problemas frecuentes](../problemas/#la-ia-no-se-instala).

## Dónde se guarda

En `%LOCALAPPDATA%\MidiChartsAutoEditor\ai`, fuera de la carpeta del programa. Hay que instalarla en cada equipo.

## Dónde se procesa la canción

En tu equipo. Internet se usa para descargar los componentes; tu audio no se envía a ningún servidor nuestro.

## Condiciones de los modelos

Algunos modelos solo permiten uso no comercial. Mira [Licencias y créditos](../licencias/) antes de usar el resultado para algo de pago.
