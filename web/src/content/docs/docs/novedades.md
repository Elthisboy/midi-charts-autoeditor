---
title: "Novedades"
description: "Cambios de cada versión publicada."
---

## 1.22.2

- **Arreglado:** al abrir una canción desde las recientes, con **Abrir archivo** o arrastrando su `.mid`, salía «La canción no tiene audio» aunque lo tuviera, o seguía puesto el audio de la canción anterior. Ahora se carga siempre el suyo.
- Cuando no hay sonido, el aviso dice por qué: no hay audio en la carpeta, está en `.opus`, no se pudo cargar o no está claro que sea de esa canción.
- **Vista 3D, notas rápidas:** las notas muy seguidas del mismo carril ya no se mezclan ni parpadean. La más cercana se ve siempre entera, también en batería.
- **Vista 3D, notas tocadas:** al reproducir, cada nota suelta un destello y un anillo de su color. Las largas brillan con chispas mientras duran, el bombo ilumina la pista a lo ancho y con Star Power todo va en cian.

## 1.22.1

- **Arreglado:** con el programa en inglés, generar la voz con coros, o crear una canción desde un enlace con **Armonías** marcada, se paraba con un error.
- Algunos textos que seguían en español en la versión en inglés.

## 1.22.0

- **En español o en inglés:** el programa usa el idioma de tu equipo. Se cambia en **Archivo → Ajustes generales… → Idioma / Language**.
- **Interfaz nueva:** colores grafito, botones más claros y textos más cortos. En **Vista → Tema** hay también un tema **Oscuro**. El icono también es nuevo.
- **Ventana principal:** la letra se lee por frases (las sílabas siguen a un clic), cada parte tiene su canal con volumen, **Editar** y **Generar**, y la vista del juego queda siempre a la derecha.
- **Pantalla de inicio:** pega un enlace de YouTube o Spotify ahí mismo. Cuando la canción está lista, **Abrir en el editor** la abre.
- **Exportar** enseña antes los avisos y te lleva a cada uno. No impide exportar.
- **Slides en las voces:** donde la voz pasa de un tono a otro sin cortar la sílaba, el juego dibuja una línea en vez de un salto. En el editor de voces, **K** convierte notas en slide y **Mayús+K** lo quita.
- **Octavas en las voces:** la IA comprueba con la voz cantada que ninguna sílaba quede una octava arriba o abajo, y **Revisar las voces** avisa si una canción ya hecha tiene un salto así.
- **Duetos:** antes de importar puedes revisar quién canta cada línea, corregir unas pocas y pulsar **Reconocer el resto**. También sirven como pista un karaoke de UltraStar o una letra con los nombres.

## 1.21.2

- **Mini recorrido:** al abrir el programa, cinco pasos cortos explican cómo ir de una canción vacía a una lista para jugar. Marca **No volver a mostrar** para que no salga más. Lo tienes siempre en **Ayuda → Mini recorrido**.
- **Guía de uso:** esta guía se abre desde **Ayuda → Guía de uso (web)** y desde la pantalla de inicio. Las ventanas de la IA y la de canciones desde un enlace tienen un botón **Guía** que lleva a su página.

## 1.21.1

- **Instalador rápido de la IA:** en **IA → Instalar la IA**, y también en la pantalla de inicio. Pone de una vez el motor, los modelos de voz e instrumentos y el descargador de YouTube, y dice qué está instalado, qué falta y cuánto ocupa.
- Puedes parar la instalación y seguir otro día, y volver a intentar solo lo que falló.
- **Node.js ya no hay que instalarlo aparte** para usar Fretformer 3: si no lo tienes, lo pone el instalador.
- Si paras una descarga a medias, el modelo ya no queda roto.
- Desactivar la búsqueda de actualizaciones al iniciar ya no se olvida.

## 1.21.0

- **Duetos de un hombre y una mujer:** cada uno sale con su letra y su propio tono, también cuando cantan a la vez o se responden. Revisa quién canta cada frase. El primer dueto descarga un modelo de 527 MB.
- **El programa se actualiza solo.** Puedes desactivarlo en **Ayuda**. Si tienes una versión anterior, instala la 1.21.0 a mano.
- **Canciones desde un enlace:** encuentran más letras, avisan si falta la letra y salen con el nombre limpio. Si YouTube rechaza la descarga, el programa actualiza yt-dlp y lo intenta otra vez.
- **Guitarra:** ya no se pierde el primer acorde de las canciones que empiezan de golpe, y las marcas HOPO siguen las reglas del juego.
- **Bajo y batería:** más precisos.
- **Analizar una carpeta de canciones:** revisa la colección entera y arregla lo que elijas. Está en la pantalla de inicio.
- **UltraStar y voces:** el karaoke se coloca sobre la voz del audio, y cada palabra se reparte mejor en sus notas.
- **Ajustes e IA** se guardan ahora en carpetas llamadas `MidiChartsAutoEditor`. Antes era `MidiLyricEditor`. Si ya tenías la IA, sigue en su sitio.
- **La IA se vuelve a instalar** la primera vez, por seguridad: unos 2,8 GB. Los modelos descargados se comprueban con SHA-256.

## 1.20.3

- Los modelos de IA propios van incluidos: instrumentos, voz, armonías y dificultades.
- La IA genera también [armonías y duetos](../ia-voz/).
- Puedes crear [canciones desde un enlace](../primera-cancion/#desde-un-enlace) de YouTube o Spotify.
- El programa puede aprender de tus correcciones de voz.
- El código de entrenamiento es público.

## 1.20.2

- El código es público, con licencia AGPL-3.0.
- GitHub compila las descargas a partir de ese código, y [se puede comprobar](../instalar/).
- El programa funciona igual que en la 1.20.1.

## 1.20.1

Primera versión pública.

- Editor de letra, notas de voz y hasta tres armonías.
- Editor de guitarra, bajo, batería y teclado, con autopista en 3D.
- Importación de karaokes de UltraStar, de uno en uno o por lotes.
- IA opcional para el primer borrador de la voz y los instrumentos.
- Movimiento de labios para YARG.
