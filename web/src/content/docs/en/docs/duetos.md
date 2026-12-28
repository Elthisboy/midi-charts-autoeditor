---
title: "Duets"
description: "Two singers, each on their own voice."
---

In a duet, the lead (V0) has the full lyrics, which is what a single player sings. Each singer also gets a harmony: one in V1 and the other in V2.

## With the AI

1. Open **IA → Generar la voz con IA…** (Generate vocals with AI).
2. Under **¿Qué voces hay en la canción?** (Which voices are in the song?), choose duet.
3. Paste the lyrics and mark who sings each line (below).
4. Generate, listen and import.

In a duet between a man and a woman, each one gets their own lyrics and pitch. The first time, a 527 MB model is downloaded. With two men, two women or very similar voices, the result is worse.

## Mark who sings

Select lines and use the buttons, or type the marks:

| Mark | Meaning |
|---|---|
| `V1:` at the start | Sung by the first person |
| `V2:` at the start | Sung by the second |
| `V1+V2:` | The whole line in two voices |
| `(text)` | Only the other voice |
| `[text]` | Both at once, each with their own note |
| `{text}` | The other voice sings it over the lead |

Example:

```text
V1: Tonight I want to see you
V2: I want to see you too
V1+V2: And dance until the morning
```

## Review who got what

The window shows who sings each word. Lines where the detector is unsure are flagged: listen to them. If the singers are swapped, use **A ↔ B**. If one line is wrong, mark it and generate again.

## From a link or UltraStar

- In [Songs from a link](../desde-enlace/), the **Dueto** box is ticked based on the artists. Change it if it guessed wrong.
- In [UltraStar](../ultrastar/), files with two singers can be split between the harmonies on import.
