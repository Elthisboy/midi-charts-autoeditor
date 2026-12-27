"""
Two people who say different words at once, told apart by the letters on their own stem (used by vocalai.duet_voices).

The timbre alone gives both all of «Un camino largo, cada piedra es distinta»; but on his stem only «un camino largo» can be
read, held, and on hers only the answer. In unison both stems read the same, or one of them is a blur: nothing is changed.
"""
from __future__ import annotations

import numpy as np

FRAME = 0.02
# nats per letter: how well each one's part has to be read, what they gain without the other's part, and both together.
# In 18 official duets it changes next to nothing; it is for the songs that cross their lines
READ, GAIN, SUM, LETTERS = -3.3, 4.0, 11.5, 5
# the same for whole lines, one after the other (many say the same words). A very big gain needs a little less, and so does who
# also gets words they did not have (worth WORD each letter)
ALONE, WORDS = 0.5, 8          # see moving
CLEAR, SURE, HUGE, BLURRED, LESS, WORD = -2.4, 9.0, 11.0, -3.0, 2.0, 2.0
APART = 3.0                     # s: between two letters of a word
BEFORE, AFTER, CLOSE, MOST = 0.4, 0.4, 2.5, 6


def _lines(reader, aligned: dict, who: dict) -> list:
    """[(line, [(word, start, end, clean text)])] in time order."""
    import vocalai as va
    out = []
    for li, line in enumerate(aligned["lines"]):
        ws = [((li, wi), w["start"], w["end"], va.clean_word(w["text"])) for wi, w in enumerate(line["words"]) if w.get("chars") and (li, wi) in who]
        ws = [w for w in ws if reader.ids(w[3])]
        if ws:
            out.append(ws)
    return sorted(out, key=lambda ws: ws[0][1])


def _read(reader, g: int, a: float, b: float, texts: list) -> np.ndarray:
    return reader.fits(g, a, b, texts) * ((b - a) / FRAME)


def _letters(reader, ws: list) -> int:
    return sum(len(reader.ids(w[3])) for w in ws)


def _answers(reader, units: list, after: list | None, who: dict, told: dict, join) -> tuple | None:
    """The best way to give each of these lines to one of the two (or both), if the letters leave no doubt. → (gain, {singer: words}, start, {singer: end})"""
    from duet import BOTH, MAN, WOMAN
    from itertools import product
    if any(told.get(w[0]) for u in units for w in u):
        return None
    free = [i for i, u in enumerate(units) if len({who[w[0]] for w in u}) > 1 or who[u[0][0]] == BOTH]
    if not free:
        return None
    a, z = max(0.0, units[0][0][1] - BEFORE), max(w[2] for w in units[-1]) + AFTER
    # where only the other one goes on, their last word may still be held
    b = {g: max(z, after[-1][2]) if after and after[0][1] - z < CLOSE and all(who[w[0]] == 1 - g for w in after) else z for g in (MAN, WOMAN)}
    now = {g: [w for u in units for w in u if who[w[0]] in (g, BOTH)] for g in (MAN, WOMAN)}
    asked: dict = {MAN: {}, WOMAN: {}}
    ways = []
    for way in product((MAN, WOMAN, BOTH), repeat=len(free)):
        c = dict(zip(free, way))
        new = {g: [w for i, u in enumerate(units) for w in u if c.get(i, who[w[0]]) in (g, BOTH)] for g in (MAN, WOMAN)}
        if all(new.values()) and not any(w in new[WOMAN] and who[w[0]] != BOTH for w in new[MAN]):
            ways.append(new)
            for g in new:
                asked[g][join(new[g])] = 0.0
    for g in asked:
        if not now[g]:
            return None
        asked[g][join(now[g])] = 0.0
        for t, v in zip(asked[g], _read(reader, g, a, b[g], list(asked[g]))):
            asked[g][t] = v
    if not ways:
        return None
    new = max(ways, key=lambda z: sum(asked[g][join(z[g])] for g in z))
    gains, enough = [], True
    for g in new:
        lost, got = [w for w in now[g] if w not in new[g]], [w for w in new[g] if w not in now[g]]
        if not lost and not got:
            continue
        more = asked[g][join(new[g])] - asked[g][join(now[g])] + WORD * (_letters(reader, got) - _letters(reader, lost) if got else 0)
        gain = more / max(LETTERS, _letters(reader, lost + got))
        if _letters(reader, new[g]) < LETTERS or asked[g][join(new[g])] / _letters(reader, new[g]) < (BLURRED if gain >= HUGE else CLEAR):
            return None
        enough &= gain >= (LESS if got and lost else GAIN)
        gains.append(gain)
    if not gains or not enough or sum(gains) < SURE:
        return None
    return sum(asked[g][join(new[g])] - asked[g][join(now[g])] for g in new), new, a, b


def moving(heard, reader, g: int, windows: dict, lost: list) -> float:
    """
    How much of the time of the words `lost` (as the other one says them) the singer g sings something else: not silent, not
    the other's voice leaked in, not their own words nor the last of them held. In unison they do: the letters were only a blur.
    """
    from duet import HOP, MAN
    if _letters(reader, lost) <= WORDS:                     # a word or two: their own next one begins there
        return 0.0
    o = 1 - g
    m, v, mo, vo = (heard.mm, heard.vm, heard.mf, heard.vf) if g == MAN else (heard.mf, heard.vf, heard.mm, heard.vm)
    own, other = heard.db[1 + g], heard.db[1 + o]
    f = np.zeros(heard.n, bool)
    a, b, ws = windows[o]
    at = 0
    placed = reader.place(o, a, b, " ".join(w[3] for w in ws))
    for w in ws:
        got = [z for z in placed if at <= z[0] < at + len(w[3])]
        at += len(w[3]) + 1
        if got and w in lost:
            f[int(got[0][1] / HOP):int(got[-1][2] / HOP) + 1] = True
    a, b, ws = windows[g]
    placed = reader.place(g, a, b, " ".join(w[3] for w in ws))
    for n, (_, s, e, _) in enumerate(placed):
        i, j = int(s / HOP), int(e / HOP) + 1
        end = int(placed[n + 1][1] / HOP) if n + 1 < len(placed) and placed[n + 1][1] - e < 0.5 else heard.n
        z = m[i:j][v[i:j]]
        hold = float(np.median(z)) if len(z) else 0.0
        quiet = 0
        while j < end and quiet < 15:                       # held: the same note, or gliding to the next
            quiet = 0 if v[j] and abs(m[j] - hold) < 1.2 else quiet + 1
            j += 1
        f[i:j - quiet] = False
    if not f.any():
        return 0.0
    d = np.abs(m - mo)
    leak = vo & ((d < 0.7) | (np.abs(d - 12) < 0.7)) & (own < other - 6)
    return float((v & (own > -24) & ~leak)[f].mean())


def share_out(heard, reader, aligned: dict, who: dict, told: dict | None = None) -> dict:
    """
    Changes who: a line begun by one and ended by the other, and two lines sung one over the other.
    → {singer: {(line, word): [(index of the letter, start, end, score)]}} where they say the words of those lines.
    """
    from duet import BOTH, MAN, WOMAN
    told = told or {}
    lines = _lines(reader, aligned, who)
    join = lambda ws: " ".join(w[3] for w in ws)
    windows: dict = {MAN: [], WOMAN: []}

    def good(parts: list, reads: list, gains: list) -> bool:
        return (all(_letters(reader, p) >= LETTERS for p in parts) and min(reads) >= READ and min(gains) >= GAIN and sum(gains) >= SUM)

    def ends(n: int) -> float:
        """The last word may be held, and heard later than where it was squeezed: up to the next line but one."""
        return max(w[2] for w in lines[n]) + AFTER

    for n, ws in enumerate(lines):
        if len(ws) < 2 or any(told.get(w[0]) for w in ws) or not any(who[w[0]] == BOTH for w in ws):
            continue
        a, b = max(0.0, ws[0][1] - BEFORE), ends(n)
        k = len(ws)
        texts = [join(ws)] + [join(ws[:p]) for p in range(1, k)] + [join(ws[p:]) for p in range(1, k)]
        size = [_letters(reader, ws)] + [_letters(reader, ws[:p]) for p in range(1, k)] + [_letters(reader, ws[p:]) for p in range(1, k)]
        f = {g: _read(reader, g, a, b, texts) for g in (MAN, WOMAN)}
        s, p, g = max((f[g][p] + f[1 - g][k - 1 + p], p, g) for p in range(1, k) for g in (MAN, WOMAN))
        q = k - 1 + p
        if not good([ws[:p], ws[p:]], [f[g][p] / size[p], f[1 - g][q] / size[q]],
                    [(f[g][p] - f[g][0]) / (size[0] - size[p]), (f[1 - g][q] - f[1 - g][0]) / (size[0] - size[q])]):
            continue
        # «…largo, ahora» held from the line before is not the end of this one
        x, y = (reader.place(o, a, b, join(z)) for o, z in ((g, ws[:p]), (1 - g, ws[p:])))
        if not x or not y or y[0][1] < x[0][1]:
            continue
        for i, w in enumerate(ws):
            who[w[0]] = g if i < p else 1 - g
        windows[g].append((a, b, ws[:p]))
        windows[1 - g].append((a, b, ws[p:]))
    # answers line by line: «que caminar… (que caminar) / que dibujar… (que preguntar)»
    units: list = []
    for ws in lines:
        cut = [i for i in range(1, len(ws)) if who[ws[i][0]] != who[ws[i - 1][0]]]
        if len(cut) != 1 or any(who[w[0]] == BOTH for w in ws):
            cut = []
        units += [ws[i:j] for i, j in zip([0] + cut, cut + [len(ws)])]
    n = 0
    while n < len(units):
        best = None
        for m in range(n + 1, min(n + MOST, len(units))):
            if units[m][0][1] - max(w[2] for w in units[m - 1]) > CLOSE:
                break
            got = _answers(reader, units[n:m + 1], units[m + 1] if m + 1 < len(units) else None, who, told, join)
            if got and (best is None or got[0] > best[0]) and ALONE >= max(
                    moving(heard, reader, g, {h: (got[2], got[3][h], got[1][h]) for h in got[3]},
                           [w for u in units[n:m + 1] for w in u if who[w[0]] in (g, BOTH) and w not in got[1][g]]) for g in got[3]):
                best = (*got, m)
        if best is None:
            n += 1
            continue
        _, new, a, b, m = best
        for g, ws in new.items():
            for w in ws:
                who[w[0]] = g if w not in new[1 - g] else BOTH
            windows[g].append((a, b[g], ws))
        n = m + 1
    out: dict = {MAN: {}, WOMAN: {}}
    for g in windows:
        for a, b, ws in windows[g]:
            if not ws:
                continue
            at, placed = 0, reader.place(g, a, b, join(ws))
            for w in ws:
                raw = aligned["lines"][w[0][0]]["words"][w[0][1]]
                got = [z for z in placed if at <= z[0] < at + len(w[3])]
                chars = [c for c in raw["chars"] if reader.ids(c["c"])]
                at += len(w[3]) + 1
                if len(got) == len(chars):
                    out[g][w[0]] = [(c["i"], s, e, sc) for c, (_, s, e, sc) in zip(chars, got)]
    return out


def together_letters(chars: list) -> list:
    """The letters of a word, without those read seconds after the rest (in what the other one sings)."""
    out = [chars[0]]
    for i, a, b, sc in chars[1:]:
        if a - out[-1][1] > APART:
            a = min(out[-1][2], out[-1][1] + 0.1)
            b = a + 0.1
        out.append((i, a, max(b, a + 0.02), sc))
    return out


def crossing(said: dict, aligned: dict, who: dict) -> list:
    """
    [(start, end)] of the lines shared out that sound over one of the other singer: from the first of their words to the
    last, where each one says them and where the whole voice had them.
    """
    from duet import BOTH
    spans = []                                              # singer, line, start, end, shared out
    for li, line in enumerate(aligned["lines"]):
        for g in said:
            at, new = [], False
            for wi, w in enumerate(line["words"]):
                if who.get((li, wi)) not in (g, BOTH):
                    continue
                if w.get("chars"):
                    at.append((w["start"], min(w["end"], w["start"] + 1)))
                chars = said[g].get((li, wi))
                if chars:                                   # the last letter lasts until the next word: not its end
                    at.append((chars[0][1], min(chars[-1][2], chars[-1][1] + 0.5)))
                    new = True
            if at:
                spans.append((g, li, min(a for a, _ in at), max(b for _, b in at), new))
    return sorted({(a, b) for g, li, a, b, new in spans if new
                   and any(o != g and min(b, y) - max(a, x) > 0.2 for o, _, x, y, _ in spans)})
