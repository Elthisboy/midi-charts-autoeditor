---
title: "Duets"
description: "Two singers, each on their own voice."
---

In a duet, the lead (V0) has the full lyrics, which is what a single player sings. Each singer also gets a harmony: one in V1 and the other in V2.

## With the AI

1. Open **AI → Generate vocals with AI**.
2. Under **What voices does the song have?**, choose duet.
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

The window shows who sings each word. Lines where the detector is unsure are flagged: listen to them. If the singers are swapped, use **A ↔ B**. If one line is wrong, change its singer in the list **Who sings each line** before importing. There is no need to generate again.

### Recognising the rest by voice

From version 1.22.0. It helps most when two men or two women sing:

1. Fix the lines that are wrong and tick **✓** on the ones that are right. You need at least three per singer, one second or longer, where only one of them sings.
2. Press **Recognise the rest**. The program compares the voice of the other lines with your samples.
3. Listen to some of the changed lines, shown in italics.

If the voices are too alike, too many lines are unclear, or the split already had your samples right, nothing changes and it tells you. **Detected split** goes back to the first split. Mark lines that both sing at once by hand with **AB**.

### Using a karaoke file or lyrics with names

From version 1.22.0. If someone has already written who sings each part, the program can use it as a clue:

- **UltraStar karaoke…**: choose a `.txt` file with two singers (with `P1` and `P2`).
- **Paste lyrics with names**: copy lyrics that say who sings and press the button. `[Verse 1: Ana]`, `Ana: …` or the name alone on a line all work.
- **Search in the browser**: opens a Google search with the title and the artist, so you can copy the lyrics yourself.

Your lyrics do not change. The program compares the clue with the voices in the song and only applies it if they match. If it comes from another version, or the split already agreed, nothing changes and it tells you. **Detected split** undoes this too.

## From a link or UltraStar

- In [Songs from a link](../desde-enlace/), the **Duet** box is ticked based on the artists. Change it if it guessed wrong.
- Since 1.22.0, for those duets the program looks by itself in [AMLL](https://github.com/amll-dev/amll-ttml-db) for who sings each line. It uses what it finds only if it matches the voices; otherwise the detected split stays. The **Log** says what happened. It has few songs and hardly any in Spanish. Turn it off with **Look up who sings in duets**.
- In [UltraStar](../ultrastar/), files with two singers can be split between the harmonies on import.
