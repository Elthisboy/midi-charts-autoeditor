"""
What each singer of a duet really sings, heard on their own stem (after duet.who_sings):

  1. relocate   the words the lyrics give them, placed on their own stem: when they interrupt each other the
                sequential alignment of the whole vocal track has to put one after the other;
  2. rewrite    what one of them sings under or between the words of the other and the lyrics do not say: «ooh
                yeah», «mmm», or an echo of the words around.
"""
from __future__ import annotations

import math

import numpy as np

FRAME = 0.02                    # CTC frame (s)
SLACK, PULL = 0.15, 6.0         # a word may move this much for free (s), then every letter costs this per second (nats)
# see rewrite / turns / relocate; chosen on 8 duets (tools/bench/duets.py, official text of each voice)
LISTEN = True
FIT = 3.0                       # an answer has to be heard at least this well (nats per letter)
NEAR = 0.35                     # s: see own_words
ECHO = 0.32                     # two stretches this alike are the same word 1 time in 5, two different words 1 in 50 (23 duets)
KEEP, LETTER, SURE, SHORT, TURN, BETTER = 5.0, 1.5, 0.85, 0.3, 0.4, 1.0
CLOSED = -8.0                   # dB, see closed
SOUNDS = {
    "en": (("OH", "Oh"), ("OOH", "Ooh"), ("YEAH", "Yeah"), ("OH YEAH", "Oh yeah"), ("OOH YEAH", "Ooh yeah"), ("M", "Mmm"), ("HM", "Mmm"),
           ("HEY", "Hey"), ("AH", "Ah"), ("WHOA", "Whoa"), ("OH NO", "Oh no"), ("NO", "No")),
    "es": (("OH", "Oh"), ("UH", "Uh"), ("AH", "Ah"), ("EH", "Eh"), ("YEAH", "Yeah"), ("YE", "Yeah"), ("OH YEAH", "Oh yeah"), ("M", "Mmm"), ("HM", "Mmm"),
           ("HEY", "Hey"), ("OH NO", "Oh no"), ("NO", "No")),
}


SOUND_TEXTS = {t for x in SOUNDS.values() for _, t in x if " " not in t}


class Reader:
    """The letters heard on each stem: emissions of the aligner's model."""

    def __init__(self, stems: dict, model_name: str, device: str):
        import vocalai as va
        import torch
        from transformers import Wav2Vec2ForCTC, Wav2Vec2Processor
        processor = Wav2Vec2Processor.from_pretrained(model_name)
        model = Wav2Vec2ForCTC.from_pretrained(model_name).to(device).eval()
        tok = processor.tokenizer
        self.vocab = tok.get_vocab()
        self.blank = self.vocab.get("<blank>", tok.pad_token_id)
        d = getattr(tok, "word_delimiter_token", None)
        self.delim = d if d in self.vocab else None
        self.logp = {g: va._emissions_quiet(model, processor, y, device) for g, y in stems.items()}
        del model
        if device.startswith("cuda"):
            torch.cuda.empty_cache()

    def ids(self, text: str) -> list:
        out = []
        for c in text:
            if c == " ":
                if self.delim and out:
                    out.append(self.vocab[self.delim])
                continue
            t = next((self.vocab[x] for x in (c, c.lower(), c.upper()) if x in self.vocab), None)
            if t is not None:
                out.append(t)
        return out

    def fits(self, g: int, a: float, b: float, texts: list) -> np.ndarray:
        """log P(text | what the stem g holds in [a, b]) of every text, per frame."""
        import torch
        lp = torch.from_numpy(np.asarray(self.logp[g][max(0, int(a / FRAME)):int(math.ceil(b / FRAME))], dtype=np.float32))
        out = []
        for t in texts:
            ids = self.ids(t)
            if not ids or len(lp) < len(ids) + 1:
                out.append(-1e9)
                continue
            loss = torch.nn.functional.ctc_loss(lp[:, None], torch.tensor([ids]), torch.tensor([len(lp)]), torch.tensor([len(ids)]),
                                                blank=self.blank, reduction="sum")
            out.append(-float(loss) / len(lp))
        return np.array(out)


    def place(self, g: int, a: float, b: float, text: str) -> list:
        """The letters of the text on the stem g inside [a, b]: [(index in the text, start, end, score)]."""
        import vocalai as va
        i0 = max(0, int(a / FRAME))
        lp = np.asarray(self.logp[g][i0:int(math.ceil(b / FRAME))], dtype=np.float32)
        at = [(i, self.ids(c)[0]) if c != " " else (i, self.vocab[self.delim]) for i, c in enumerate(text) if (self.ids(c) if c != " " else self.delim)]
        st = np.asarray(va.ctc_forced_align(lp, [t for _, t in at], self.blank))
        out = []
        for n, (i, tok) in enumerate(at):
            t = np.flatnonzero(st == 2 * n + 1)
            if len(t) and text[i] != " ":
                out.append((i, round((i0 + t[0]) * FRAME, 3), round((i0 + t[-1] + 1) * FRAME, 3), round(float(lp[t, tok].mean()), 2)))
        return out


def _bare(w: dict) -> str:
    import vocalai as va
    return va.clean_word(w["text"])


def relocate(aligned: dict, mine: set, reader: Reader, g: int, near_turn: set) -> int:
    """The words `mine` {(line, word)} placed again on the stem g, near where they were. In place; how many moved."""
    import vocalai as va
    keys = sorted((k for k in mine if aligned["lines"][k[0]]["words"][k[1]].get("chars")),
                  key=lambda k: aligned["lines"][k[0]]["words"][k[1]]["start"])
    lp = np.asarray(reader.logp[g], dtype=np.float32)
    T = len(lp)
    tokens, refs, centre = [], [], []
    for k in keys:
        w = aligned["lines"][k[0]]["words"][k[1]]
        if reader.delim and tokens:
            tokens.append(reader.vocab[reader.delim])
            refs.append(None)
            centre.append(w["start"])
        for c in w["chars"]:
            ids = reader.ids(c["c"])
            if ids:
                tokens.append(ids[0])
                refs.append((k, c["i"], c["c"]))
                centre.append(c["start"])
    if not tokens or T < len(tokens) * 2 + 2:
        return 0
    path = va.ctc_forced_align(lp, tokens, reader.blank, pull=(np.array(centre) / FRAME, SLACK / FRAME, PULL * FRAME))
    placed: dict = {}
    st = np.asarray(path)
    for n, r in enumerate(refs):
        if r is None:
            continue
        t = np.flatnonzero(st == 2 * n + 1)
        if len(t):
            placed.setdefault(r[0], []).append({"i": r[1], "c": r[2], "start": round(t[0] * FRAME, 3), "end": round((t[-1] + 1) * FRAME, 3),
                                                "score": round(float(lp[t, tokens[n]].mean()), 2)})
    moved, was = 0, {}
    for k, chars in placed.items():
        if k not in near_turn:
            continue
        w = aligned["lines"][k[0]]["words"][k[1]]
        # how well its letters are heard where it was: it only moves for a clearly better place
        there = np.mean([lp[max(0, int(c["start"] / FRAME)):int(c["end"] / FRAME) + 1, reader.ids(c["c"])[0]].max(initial=-20.0)
                         for c in w["chars"] if reader.ids(c["c"])])
        here = np.mean([lp[int(c["start"] / FRAME):int(c["end"] / FRAME) + 1, reader.ids(c["c"])[0]].max(initial=-20.0) for c in chars])
        if here < there + BETTER:
            continue
        moved += abs(w["start"] - chars[0]["start"]) > 0.15
        was[k] = {c: w[c] for c in ("chars", "start", "end", "score") if c in w}
        w["chars"], w["start"], w["end"] = chars, chars[0]["start"], chars[-1]["end"]
        w["score"] = round(float(np.mean([c["score"] for c in chars])), 2)
    # one word moved and its neighbour did not: a line keeps its order
    for li in {k[0] for k in was}:
        t = [aligned["lines"][li]["words"][k[1]]["start"] for k in sorted(keys) if k[0] == li]
        if any(b <= a for a, b in zip(t, t[1:])):
            for k in was:
                if k[0] == li:
                    aligned["lines"][li]["words"][k[1]].update(was[k])
    return moved


def after_pause(heard, aligned: dict, who: dict, reader: Reader, g: int) -> int:
    """
    A short word of g alone that was put before a pause, at the tail of the word before («ventaana… de papel»), when the
    voice comes back after the pause with no word to say and its letters are read there clearly better. In place; how many.
    """
    from duet import HOP
    m, v, db, *_ = _own(heard, g)
    words = sorted(((w["start"], (li, wi), w) for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"])
                    if w.get("chars") and who.get((li, wi)) in (g, 2)), key=lambda z: z[0])
    lp, n = reader.logp[g], 0
    loud = v & (db > -12)
    for (s, key, w), (nxt, _, _) in zip(words, words[1:]):
        t = _bare(w)
        if who[key] != g or len(t) > 3 or not 0.4 < nxt - s < 2:
            continue
        a, b = int(s / HOP) + 5, int((nxt - 0.2) / HOP)
        d = np.flatnonzero(np.diff(np.concatenate([[1], loud[a:b].astype(int), [1]])))
        rests = [a + j for i, j in zip(d[::2], d[1::2]) if j - i >= 12 and a + j < b]
        if not rests:
            continue
        chars = reader.place(g, rests[-1] * HOP - 0.1, nxt - 0.04, t)
        if len(chars) != len(w["chars"]) or chars[0][1] > rests[-1] * HOP + 0.2:
            continue
        best = lambda at: np.mean([lp[max(0, int(x / FRAME)):int(y / FRAME) + 1, reader.ids(c)[0]].max(initial=-20.0) for c, x, y in at if reader.ids(c)])
        if best([(t[i], x, y) for i, x, y, _ in chars]) < best([(c["c"], c["start"], c["end"]) for c in w["chars"]]) + BETTER:
            continue
        for c, (_, x, y, sc) in zip(w["chars"], chars):
            c.update(start=x, end=y, score=sc)
        w["start"], w["end"] = chars[0][1], chars[-1][2]
        n += 1
    return n


def turns(aligned: dict, who: dict) -> set:
    """The words of the lines where the singer changes with hardly a breath: one may be singing over the other."""
    words = sorted((w["start"], w["end"], (li, wi)) for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"])
                   if w.get("chars") and (li, wi) in who)
    lines = set()
    for a, b in zip(words, words[1:]):
        if who[a[2]] != who[b[2]] and b[0] - a[1] < TURN:
            lines |= {a[2][0], b[2][0]}
    return {k for _, _, k in words if k[0] in lines}


def stretches(heard, g: int, min_s: float = 0.2, gap_s: float = 0.2) -> list:
    """[(start, end)] where the singer g sounds on their stem, and it is not the other one leaked into it."""
    from duet import HOP
    own, other = (1, 2) if g == 0 else (2, 1)
    v, m, vo, mo = (heard.vm, heard.mm, heard.vf, heard.mf) if g == 0 else (heard.vf, heard.mf, heard.vm, heard.mm)
    d = np.abs(m - mo)
    leak = vo & ((d < 0.7) | (np.abs(d - 12) < 0.7)) & (heard.db[own] < heard.db[other] - 6)
    f = v & (heard.db[own] > -24) & ~leak
    runs: list = []
    for i in np.flatnonzero(f):
        if runs and (i - runs[-1][1]) * HOP <= gap_s:
            runs[-1][1] = i
        else:
            runs.append([i, i])
    return [(a * HOP, (b + 1) * HOP) for a, b in runs if (b + 1 - a) * HOP >= min_s and f[a:b + 1].mean() > 0.6]


def same_voice(heard, a: float, b: float) -> bool:
    """Both stems with the same pitch and level all along: one voice, and it already has its word in the other."""
    from duet import HOP
    x = slice(int(a / HOP), int(b / HOP))
    v = heard.vm[x] & heard.vf[x]
    return v.mean() > 0.7 and (np.abs(heard.mm[x] - heard.mf[x])[v] < 0.5).mean() > 0.8 and np.median(np.abs(heard.db[1][x] - heard.db[2][x])[v]) < 3


def _own(heard, g: int):
    """The pitch, whether it sounds and the level of the singer g, and the same of the other one."""
    a, b = (heard.mm, heard.vm, heard.db[1]), (heard.mf, heard.vf, heard.db[2])
    return (*a, *b) if g == 0 else (*b, *a)


def leaked(heard, aligned: dict, who: dict, g: int) -> set:
    """
    The last word of a line of both that on this stem is only the other one's, much lower and on the same note, and right
    after it something else of their own begins: «pequeño sol» of him, «pequeño… uh» of her.
    """
    from duet import BOTH, HOP
    m, v, db, mo, vo, dbo = _own(heard, g)
    out = set()
    for li, line in enumerate(aligned["lines"]):
        ws = [(wi, w) for wi, w in enumerate(line["words"]) if w.get("chars") and who.get((li, wi)) in (g, BOTH)]
        if not ws or ws[-1][0] == 0 or ws[-1][0] != len(line["words"]) - 1 or who[(li, ws[-1][0])] != BOTH:
            continue
        wi, w = ws[-1]
        a = int(w["chars"][0]["start"] / HOP)
        i = next((i for i in range(a, min(a + 70, len(m) - 60)) if (v[i:i + 5] & (np.abs(m[i:i + 5] - mo[i:i + 5]) > 3)).all()), None)
        if i is None or i - a < 30:                         # shorter is a word both begin together before they part
            continue
        same, half = vo[a:i] & (np.abs(m[a:i] - mo[a:i]) < 0.8), a + (i - a) // 2
        if same.mean() < 0.6 or np.median(db[a:half] - dbo[a:half]) > -5:
            continue
        z = slice(i, i + 50)
        if v[z].mean() > 0.7 and (np.abs(m[z] - mo[z]) > 3)[v[z] & vo[z]].mean() > 0.7 and np.median(db[z] - dbo[z]) > 0:
            out.add((li, wi))
    return out


def goes_on(heard, aligned: dict, who: dict, g: int, drop: set, extra: list, starts: list = ()) -> list:
    """
    An «mmm» or «yeah» that is only their held word going on: the same note after the separator lost it for a moment, or a
    glide without a dip. Removes it, and the word lasts as long. → [(start, end)] of what was lost.
    """
    from duet import BOTH, HOP
    m, v, db, *_ = _own(heard, g)
    words = [w for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"])
             if w.get("chars") and who.get((li, wi)) in (g, BOTH) and (li, wi) not in drop]
    holes = []
    for e in list(extra):
        before = max((w for w in words if w["start"] < e["start"] - 0.05), key=lambda w: w["start"], default=None)
        other = max((z for z in extra if z["start"] < e["start"] - 0.05), key=lambda z: z["start"], default=None)
        if e.get("echo") or e["text"] not in SOUND_TEXTS or before is None and other is None:
            continue
        last = max(z["start"] for z in (before, other) if z is not None)
        if any(last < aligned["lines"][li]["words"][wi]["start"] < e["start"] + 0.3 for li, wi in drop if aligned["lines"][li]["words"][wi].get("chars")):
            continue                                        # what sounded in between was the other one
        if before is None or other is not None and other["start"] > before["start"]:
            if other.get("echo"):
                continue
            before = {"chars": [{"start": other["chars"][-1][1]}], "extra": other}
        a = i = int(e["start"] / HOP)
        while i > 0 and not v[i - 1] and a - i < 80:        # back to where it was heard
            i -= 1
        s = int(before["chars"][-1]["start"] / HOP)
        if i <= s or a - i >= 80 or not v[max(s, i - 100):i].any():
            continue
        if any(abs(t - e["start"]) < 0.05 for t in starts):    # it came from the other stem: a sound of its own
            continue
        if a - i >= 5 and np.median(heard.db[0][i:a]) < -28:   # nobody sings in between: it did stop
            continue
        x, y = m[max(s, i - 30):i], m[a:a + 30]
        x, y = x[v[max(s, i - 30):i]], y[v[a:a + 30]]
        if len(x) < 5 or len(y) < 5:
            continue
        gap = m[i:a]
        jump = abs(float(np.median(x[-10:]) - np.median(y[:10])))
        same = jump < 1 and (len(gap) < 3 or (np.abs(gap - np.median(x[-10:])) < 1.2).mean() > 0.6)
        glide = e["text"] == "Mmm" and jump < 4 and a - i < 30 and (a == i or db[i:a].min() > min(np.median(db[i - 10:i]), np.median(db[a:a + 10])) - 8)
        if not same and not glide:
            continue
        extra.remove(e)
        if "extra" in before:                               # one sound after another: the same one
            z = before["extra"]
            i0, s0, _, sc = z["chars"][-1]
            z["chars"][-1], z["end"] = (i0, s0, e["end"], sc), e["end"]
        else:
            before["chars"][-1]["end"] = before["end"] = e["end"]
        holes.append((i, a + 1, float(np.median(x[-10:])), float(np.median(y[:10]))))
    return holes


def closed(y: np.ndarray, hz, a: float, b: float) -> float:
    """
    How far (dB) the second and third harmonics are under the first in a stretch: a high «uh» is nearly a pure tone,
    and an «ah» is not. That high the letters are read badly. 0 = not enough voice.
    """
    from duet import HOP
    out, k = [], np.arange(1024) / 16000
    for t in np.arange(a, b, 0.03):
        i, j = int(t * 16000), int(t / HOP)
        if i < 512 or i + 512 > len(y) or j >= len(hz) or hz[j] < 330:
            continue
        z = y[i - 512:i + 512] * np.hanning(1024)
        h = [20 * np.log10(abs((z * np.exp(-2j * np.pi * hz[j] * n * k)).sum()) + 1e-9) for n in (1, 2, 3)]
        out.append(max(h[1], h[2]) - h[0])
    return float(np.median(out)) if len(out) >= 5 else 0.0


def breaks(heard, g: int, a: float, b: float) -> list:
    """Where, inside a stretch, the voice stops for a moment and comes back on a note far away: another thing begins."""
    from duet import HOP
    m, v, *_ = _own(heard, g)
    i, j = int(a / HOP), int(b / HOP)
    d = np.flatnonzero(np.diff(np.concatenate([[1], v[i:j].astype(int), [1]])))
    out = []
    for s, e in zip(d[::2] + i, d[1::2] + i):
        x, y = m[max(i, s - 20):s][v[max(i, s - 20):s]], m[e:e + 20][v[e:e + 20]]
        if e - s >= 8 and len(x) > 5 and len(y) > 5 and abs(np.median(x) - np.median(y)) >= 5:
            out.append(e * HOP)
    return out


def doubled(aligned: dict, notes: list) -> set:
    """A line that ends with the first word of the next one («…blue The / The road…»), both on the same spot: it is sung once."""
    lines = [[(w["start"], _bare(w).lower(), (li, wi)) for wi, w in enumerate(line["words"]) if w.get("chars")] for li, line in enumerate(aligned["lines"])]
    lines = [x for x in lines if x]
    sung = {(x["line"], x["word"]) for x in notes}
    return {a[-1][2] for a, b in zip(lines, lines[1:]) if len(a) > 1 and a[-1][1] == b[0][1] and 0 <= b[0][0] - a[-1][0] < 0.25 and {a[-1][2], b[0][2]} <= sung}


def listen(heard, aligned: dict, who: dict, reader: Reader, g: int, lang: str, par=None) -> tuple[set, list]:
    """
    What the singer g says, read on their own stem (duet_read): the pieces of the lyrics they say at another moment, as
    an answer, and the words of both that they do not say because they were saying that. → (drop, extra) as rewrite.
    """
    import duet_read
    from duet import BOTH
    words = sorted((w["start"], w["end"], (li, wi), _bare(w)) for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"])
                   if w.get("chars") and (li, wi) in who)
    words = [w for w in words if reader.ids(w[3])]
    sounds = [reader.ids(t) for t, _ in SOUNDS.get(lang, SOUNDS["en"]) if " " not in t]
    drop, extra, parts = set(), [], []
    runs = stretches(heard, g)
    for a, b in runs:
        if parts and a - parts[-1][1] < 0.8:
            parts[-1][1] = b
        else:
            parts.append([a, b])
    for a, b in parts:
        near = [w for w in words if a - duet_read.BEFORE < w[0] < b + duet_read.AFTER]
        i0, i1 = max(0, int((a - 0.12) / FRAME)), int(math.ceil((b + 0.12) / FRAME))
        lp = np.asarray(reader.logp[g][i0:i1], dtype=np.float32)
        if not near or len(lp) < 10:
            continue
        live = np.zeros(len(lp), bool)
        for x, y in runs:
            live[max(0, int((x - 0.12) / FRAME) - i0):max(0, int((y + 0.05) / FRAME) - i0)] = True
        got = duet_read.read(lp, i0 * FRAME, [(w[0], reader.ids(w[3]), who[w[2]] in (g, BOTH)) for w in near], sounds, reader.blank, live, par)
        said = [(i, (i0 + sp[0][0]) * FRAME, sp, sc) for i, sp, sc in got]
        home = {i for i, t, *_ in said if i < len(near) and abs(t - near[i][0]) < duet_read.NEAR}
        pieces: list = []                                   # words in a row of the lyrics, away from their place
        for n, (i, t, sp, sc) in enumerate(said):
            if i >= len(near) or i in home and abs(t - near[i][0]) < duet_read.NEAR:
                continue
            if pieces and pieces[-1][-1][0] == n - 1 and pieces[-1][-1][1] == i - 1:
                pieces[-1].append((n, i, t, sp, sc))
            else:
                pieces.append([(n, i, t, sp, sc)])
        for q in pieces:
            letters = sum(len(near[i][3]) for _, i, *_ in q)
            if len(q) < 2 or letters < 9:
                continue
            s, n = q[0][2], q[-1][0]
            after = said[n + 1][1] if n + 1 < len(said) else b
            e = min(after, max([y for x, y in runs if x <= (i0 + q[-1][3][-1][1]) * FRAME + 0.1], default=b))
            done = (i0 + q[-1][3][-1][1] + 1) * FRAME
            read_here = {near[i][2] for i in home}
            under = [w for w in near if who[w[2]] in (g, BOTH) and w[2] not in drop and w[2] not in read_here and min(w[1], done) - max(w[0], s) > min(0.1, 0.5 * (w[1] - w[0]))]
            gone = {w[2] for w in under} | drop
            e = max(done, min([e] + [w[0] for w in near if who[w[2]] in (g, BOTH) and w[2] not in gone and w[0] > done - 0.05]))
            said_it = " ".join(near[i][3] for _, i, *_ in q)
            if reader.fits(g, s - 0.1, done + 0.1, [said_it])[0] * ((done - s + 0.2) / FRAME) < -FIT * letters:
                continue
            if any(who[w[2]] == g for w in under):
                continue
            text, chars = "", []
            li, wi = near[q[0][1]][2]
            # it began a word before: a loose «I» read right before «by the lake» is the end of «waiting»
            first = near[q[0][1] - 1] if q[0][1] and near[q[0][1] - 1][2] == (li, wi - 1) else None
            i, t = said[q[0][0] - 1][:2] if q[0][0] else (len(near), 0.0)
            if first and i < len(near) and len(near[i][3]) <= 2 < len(first[3]) and s - t < 0.35 and who[near[i][2]] == BOTH:
                text = aligned["lines"][li]["words"][wi - 1]["text"]
                chars = reader.place(g, t - 0.2, s, text)
                under = [near[i]] + under
            drop |= {w[2] for w in under}
            for _, i, _, sp, sc in q:
                li, wi = near[i][2]
                raw = aligned["lines"][li]["words"][wi]
                text += " " if text else ""
                for c, (p0, p1) in zip([c for c in raw["chars"] if reader.ids(c["c"])], sp):
                    chars.append((len(text) + c["i"], round((i0 + p0) * FRAME, 3), round((i0 + p1 + 1) * FRAME, 3), round(sc, 2)))
                text += raw["text"]
            chars[-1] = (*chars[-1][:2], round(max(e, chars[-1][2]), 3), chars[-1][3])
            extra.append({"line": near[q[0][1]][2][0], "start": chars[0][1], "end": chars[-1][2], "text": text, "was": " ".join(w[3] for w in under), "chars": chars, "echo": True})
    return drop, extra


def again(heard, aligned: dict, who: dict, reader: Reader, g: int, y: np.ndarray, drop: set, extra: list) -> int:
    """
    «So cold… so cold» over her «to go»: the end of a stretch that repeats the words just said, by its sound and by its
    letters, where the lyrics have as many words of both. Changes drop and extra; how many.
    """
    import duet_read
    from duet import BOTH
    words = sorted((w["start"], w["end"], (li, wi), _bare(w)) for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"])
                   if w.get("chars") and (li, wi) not in drop and who.get((li, wi)) in (g, BOTH))
    n = 0
    for a, b in stretches(heard, g):
        here = [w for w in words if a - 0.15 < w[0] < b]
        if any(x["start"] < b and a < x["end"] for x in extra):
            continue
        for k in (3, 2):
            x, z = here[-2 * k:-k], here[-k:]
            if len(x) < k or any(who[w[2]] != BOTH for w in z):
                continue
            s1, s2 = x[0][0], z[0][0]
            old, new = (" ".join(w[3] for w in q) for q in (x, z))
            if old.lower() == new.lower() or len(old) < 6 or not (0.5 < s2 - s1 < 2 and 0.5 < b - s2 < 2) or alike(y, [(s1, s2), (s2, b)]) > 0.5:
                continue
            f = reader.fits(g, s2 - 0.05, b + 0.1, [old, new]) * ((b - s2 + 0.15) / FRAME) + duet_read.LETTER * np.array([len(old), len(new)])
            if f[0] < f[1] + 2:
                continue
            text = " ".join(aligned["lines"][w[2][0]]["words"][w[2][1]]["text"] for w in x)
            chars = reader.place(g, s2 - 0.05, b + 0.1, text)
            if not chars:
                continue
            drop |= {w[2] for w in z}
            extra.append({"line": x[0][2][0], "start": chars[0][1], "end": round(b, 3), "text": text, "was": new, "chars": chars, "echo": True})
            n += 1
            break
    return n


def spread(chars: list, read: str, shown: str, a: float, b: float) -> list:
    """The letters heard, for the text that is written («M» → «Mmm»: the whole word where it sounds)."""
    if read.lower() == shown.lower():
        return chars
    s = chars[0][1] if chars else a
    return [(i, s, b, chars[0][3] if chars else -5.0) for i, c in enumerate(shown) if c != " "]


def rewrite(heard, aligned: dict, who: dict, reader: Reader, g: int, lang: str, sings, theirs: list = (), known: tuple = ((), ())) -> tuple[set, list]:
    """
    Stretch by stretch of the singer g: what the lyrics give them there against the sounds nobody writes down
    («ooh yeah») and against an echo of the words around («down the hill» over the end of the other one's line).
    → (the words of both they do not say, [{line, start, end, text, chars}] what they sing instead or besides).
    sings(start, end) → how likely the singer g is to sound there. theirs: the stretches already known to be theirs. keep: how much likelier (nats) the other text has
    to be than the lyrics. LETTER: what each letter is worth, or the shortest text would always win in a blurred voice.
    """
    import vocalai as va
    from duet import BOTH
    table = SOUNDS.get(lang, SOUNDS["en"])
    said = {_bare(w).upper() for line in aligned["lines"] for w in line["words"]}
    if "YEAH" in said and "HEY" not in said:                # they sound alike: the one this song uses
        table = tuple((x, "Yeah" if x == "HEY" else t) for x, t in table)
    words = sorted(((w["start"], w["end"], (li, wi), _bare(w)) for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"])
                    if w.get("chars") and (li, wi) in who))
    runs = []
    for a, b in stretches(heard, g):                        # what came from the other's stem is a sound of its own
        cut = sorted({x for x, _ in theirs if a + 0.35 < x < b - 0.35}
                     | {x for x in breaks(heard, g, a, b) if a + 0.35 < x < b - 0.5 and not any(who[w[2]] in (g, BOTH) and x - 0.3 < w[0] < x + 1 for w in words)})
        runs += list(zip([a] + cut, cut + [b]))
    for e in known[1]:                                      # already read
        runs = [z for a, b in runs for z in ((a, min(b, e["start"])), (max(a, e["end"]), b)) if z[1] - z[0] >= 0.2] if e else runs
    runs = sorted(set(runs))
    drop, extra = set(known[0]), list(known[1])
    for n, (a, b) in enumerate(runs):
        lo = max(a - 0.12, (runs[n - 1][1] + a) / 2 if n else 0.0)
        hi = min(b + 0.12, (runs[n + 1][0] + b) / 2 if n + 1 < len(runs) else b + 0.12)
        mine = [w for w in words if w[2] not in drop and who[w[2]] in (g, BOTH) and w[0] < b - 0.03 and min(w[1], b) > a - 0.05 and w[0] > a - 0.25]
        held = [w for w in words if w[2] not in drop and who[w[2]] in (g, BOTH) and w[0] <= a - 0.25 and w[1] > a + 0.1]
        if held:
            continue
        sure = any(who[w[2]] == g for w in mine)            # theirs alone: it stays, there may only be more after it
        if not mine and not any(x < b and a < y for x, y in theirs) and same_voice(heard, a, b):
            continue
        near = [w for w in words if a - 6 < w[0] < b + 2.5]
        texts = {s: t for s, t in table}
        now = " ".join(w[3] for w in mine)
        for i in range(len(near)):
            for j in range(i + 1, min(i + 6, len(near)) + 1):
                t = " ".join(w[3] for w in near[i:j])
                if j == i + 1 and t != now:
                    continue                                # a lone word is noise more often than an echo
                if sum(va._syllable_count(w[3]) for w in near[i:j]) * 0.1 <= b - a:
                    texts.setdefault(t, t)
        keys = ([now] if mine else []) + [t for t in texts if t != now]
        f = reader.fits(g, lo, hi, keys) * max(1, math.ceil(hi / FRAME) - int(lo / FRAME)) + LETTER * np.array([len(reader.ids(k)) for k in keys])
        # a hum is what a blurred voice looks like: it has to win clearly
        f -= np.array([KEEP if k in ("M", "HM") and k != now else 0.0 for k in keys])
        best = int(f.argmax())
        if mine and (best == 0 or f[best] < f[0] + KEEP):
            continue
        if mine and f" {now} ".lower() not in f" {keys[best]} ".lower():
            continue
        if sure:
            if keys[best].lower().startswith(now.lower() + " "):
                k = len(now) + 1
                at = reader.place(g, lo, hi, keys[best])
                rest = [(i - k, *z) for i, *z in at if i >= k]
                first, chars = [z for z in at if z[0] < k], [c for w in mine for c in aligned["lines"][w[2][0]]["words"][w[2][1]]["chars"]]
                if rest:                                    # its end is where the voice stops, not where the last letter was heard
                    rest[-1] = (*rest[-1][:2], round(b, 3), rest[-1][3])
                if rest and len(first) == len(chars):       # and the words of the lyrics, where they fit with what follows
                    for c, (_, s, e, sc) in zip(chars, first):
                        c.update(start=s, end=e, score=sc)
                    for _, _, (li, wi), _ in mine:
                        w = aligned["lines"][li]["words"][wi]
                        w["start"], w["end"] = w["chars"][0]["start"], w["chars"][-1]["end"]
                    extra.append({"line": mine[-1][2][0], "start": rest[0][1], "end": round(b, 3), "text": keys[best][k:], "was": now, "chars": rest})
            continue
        if mine and f" {keys[best]} ".lower() in f" {now} ".lower() or not any(x < b and a < y for x, y in theirs) and sings(a, b) < SURE or b - a < SHORT and not mine:
            continue
        drop |= {w[2] for w in mine}
        same = [f[i] for i, k in enumerate(keys) if extra and texts.get(k) == extra[-1]["text"]]
        if extra and not mine and not extra[-1].get("echo") and same and a - extra[-1]["end"] < 0.05 \
                and (max(same) == f[best] or max(same) > f[best] - KEEP and not any(abs(x - a) < 0.05 for x, _ in theirs)):
            i, s, _, sc = extra[-1]["chars"][-1]            # the same sound goes on
            extra[-1]["chars"][-1], extra[-1]["end"] = (i, s, round(b, 3), sc), round(b, 3)
            continue
        line = min(words, key=lambda w: abs(w[0] - a))[2][0]
        extra.append({"line": line, "start": round(a, 3), "end": round(b, 3), "text": texts[keys[best]], "was": now,
                      "chars": spread(reader.place(g, lo, hi, keys[best]), keys[best], texts[keys[best]], a, b)})
    return drop, extra


def alike(y: np.ndarray, spans: list) -> float:
    """How different two stretches of a voice sound ([(start, end)] * 2), whatever their speed: 0 = the same."""
    import librosa
    m = librosa.feature.mfcc(y=y, sr=16000, n_mfcc=20, hop_length=320)[1:]
    m = (m - m.mean(1, keepdims=True)) / (m.std(1, keepdims=True) + 1e-6)
    a, b = (m[:, int(s / FRAME):int(e / FRAME)] for s, e in spans)
    if min(a.shape[1], b.shape[1]) < 10 or max(a.shape[1], b.shape[1]) > 2.2 * min(a.shape[1], b.shape[1]):
        return 9.0
    d, path = librosa.sequence.dtw(a, b, metric="cosine")
    return float(d[-1, -1] / len(path))


def echoes(heard, aligned: dict, who: dict, drop: set, extra: list, y: np.ndarray, g: int, lang: str) -> int:
    """
    «Slower… oh» that is really «slower, slower»: an «oh» right after a word of the same singer that sounds like
    that word again. Changes drop and extra as rewrite gives them; how many.
    """
    from duet import BOTH
    sounds = {t for t, _ in SOUNDS.get(lang, SOUNDS["en"])}
    words = [{"k": (li, wi), "start": w["start"], "end": w["end"], "text": w["text"], "bare": _bare(w).upper(), "chars": w["chars"], "line": li}
             for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"])
             if w.get("chars") and who.get((li, wi)) in (g, BOTH) and (li, wi) not in drop]
    words += [{"k": None, "x": e, "start": e["start"], "end": e["end"], "bare": e["text"].upper()} for e in extra]
    words.sort(key=lambda w: w["start"])
    runs = stretches(heard, g)
    n = 0
    for i in range(1, len(words)):
        p, w = words[i - 1], words[i]
        if w["bare"] not in sounds or p["bare"] in sounds or not p.get("chars") or sum(c.isalpha() for c in p["bare"]) < 4:
            continue
        after = words[i + 1]["start"] if i + 1 < len(words) else w["start"] + 2
        a, b = (next((r for r in runs if r[0] - 0.15 <= t <= r[1]), None) for t in (p["start"], w["start"]))
        if not a or not b:
            continue
        # each one from where it sounds to where it stops or the next begins
        s1, e1 = p["start"], min(a[1], w["start"])
        s2, e2 = max(b[0], w["start"] - 0.2 if a == b else b[0]), min(b[1], after)
        if s2 - e1 > 0.5 or min(e1 - s1, e2 - s2) < 0.35 or alike(y, [(s1, e1), (s2, e2)]) > ECHO:
            continue
        k = (e2 - s2) / (e1 - s1)
        at = lambda t: round(min(e2, s2 + max(0.0, t - s1) * k), 3)
        new = {"line": p["line"], "start": round(s2, 3), "end": round(e2, 3), "text": p["text"], "was": w["bare"],
               "chars": [(c["i"], at(c["start"]), at(c["end"]), c.get("score", -1.0)) for c in p["chars"]]}
        if w["k"]:
            drop.add(w["k"])
        else:
            extra.remove(w["x"])
        extra.append(new)
        n += 1
    return n


def whole(heard, aligned: dict, plain: dict, who: dict, reader: Reader, g: int, drop: set, extra: list) -> int:
    """
    The answers that came out cut: «(down) the hill», «the end of the long (road)»; and from where they sound.
    plain: aligned, before moving the words to this stem. Changes extra; how many.
    """
    import vocalai as va
    from duet import BOTH, HOP, MAN
    n = 0
    level = heard.db[1 + g]
    m, v = (heard.mm, heard.vm) if g == MAN else (heard.mf, heard.vf)
    runs = stretches(heard, g)
    # the word before, that only the other one had: the end of the line said again later
    for li, line in enumerate(plain["lines"]):
        here = aligned["lines"][li]["words"]
        for wi in range(1, len(line["words"])):
            late = lambda k: line["words"][k].get("chars") and who.get((li, k)) == BOTH and (li, k) not in drop and here[k]["start"] - line["words"][k]["start"] > 0.35
            if not late(wi) or late(wi - 1) or who.get((li, wi - 1)) != 1 - g:
                continue
            j = wi
            while j + 1 < len(line["words"]) and late(j + 1):
                j += 1
            s = here[wi]["start"]
            run = next((r for r in runs if r[0] - 0.1 <= s < r[1]), None)
            if run is None:
                continue
            a = max([run[0] - 0.4] + [w["end"] for k, l2 in enumerate(aligned["lines"]) for q, w in enumerate(l2["words"])
                                      if w.get("chars") and who.get((k, q)) in (g, BOTH) and (k, q) not in drop and w["start"] < s - 0.01]
                    + [e["end"] for e in extra if e["start"] < s])
            tail = " ".join(_bare(here[k]) for k in range(wi, j + 1))
            b = here[j]["end"] + 0.1
            if s - a < 0.1:
                continue
            f = reader.fits(g, a, b, [tail, _bare(here[wi - 1]) + " " + tail]) * ((b - a) / FRAME) + LETTER * np.array([0, len(_bare(here[wi - 1]))])
            if f[1] < f[0] + 2:
                continue
            texts = [here[k]["text"] for k in range(wi - 1, j + 1)]
            at, sets = 0, []
            placed = reader.place(g, a, b, " ".join(texts))
            for t in texts:                                 # all of them again: «the» was where the «down» is
                sets.append([(i - at, *z) for i, *z in placed if at <= i < at + len(t)])
                at += len(t) + 1
            if not all(sets):
                continue
            for k, cs in zip(range(wi, j + 1), sets[1:]):
                w = here[k]
                hold = w["end"] if k == j else 0.0
                w["chars"] = [{"i": i, "c": w["text"][i], "start": x, "end": y, "score": sc} for i, x, y, sc in cs]
                w["chars"][-1]["end"] = max(w["chars"][-1]["end"], hold)
                w["start"], w["end"] = w["chars"][0]["start"], w["chars"][-1]["end"]
            extra.append({"line": li, "start": sets[0][0][1], "end": sets[0][-1][2], "text": texts[0], "was": "", "chars": sets[0], "echo": True})
            n += 1
    for e in extra:
        said = [va.clean_word(t).lower() for t in e["text"].split()]
        if len(said) < 2 and not any(z is not e and abs(z["end"] - e["start"]) < 0.3 for z in extra) \
                and not any(w.get("chars") and who.get((k, q)) == g and abs(w["end"] - e["start"]) < 0.3
                            for k, l2 in enumerate(aligned["lines"]) for q, w in enumerate(l2["words"])):
            continue
        # it starts where the voice does, not at the first letter that was understood
        if len(said) > 1 and e.get("echo"):
            i0 = i = int(e["chars"][0][1] / HOP)
            while i > 0 and i0 - i < 35 and level[max(0, i - 6):i].max() > -28:
                i -= 1
            if i0 - i >= 35:                                # the end of something else, not a breath before
                i = i0
            t = max([i * HOP] + [w["end"] for k, l2 in enumerate(aligned["lines"]) for q, w in enumerate(l2["words"])
                                 if w.get("chars") and who.get((k, q)) in (g, BOTH) and (k, q) not in drop and w["start"] < e["start"] - 0.01]
                    + [z["end"] for z in extra if z is not e and z["start"] < e["start"]])
            if 0.03 < e["start"] - t:
                c = e["chars"][0]
                e["chars"][0], e["start"] = (c[0], round(t, 3), *c[2:]), round(t, 3)
        # the last word of the line, held with its own start (the voice dips), that no letter tells apart
        last = e["chars"][-1]
        i0, i1 = int(last[1] / HOP) + 15, int(e["end"] / HOP) - 40
        if (e["end"] - last[1]) < 0.9 or i1 <= i0:
            continue
        after = None
        for line in plain["lines"]:
            ws = [w for w in line["words"] if w.get("chars")]
            t = [_bare(w).lower() for w in ws]
            k = len(ws) - 1 - len(said)
            if k >= 0 and t[k:-1] == said and -6 < ws[-1]["start"] - e["end"] < 6 and va._syllable_count(_bare(ws[-1])) == 1:
                after = ws[-1]["text"]
        if after is None or any(w.get("chars") and who.get((k, q)) in (g, BOTH) and (k, q) not in drop and e["start"] < w["start"] < e["end"] - 0.05
                                for k, l2 in enumerate(aligned["lines"]) for q, w in enumerate(l2["words"])):
            continue
        hold = float(np.median(m[i0:i1 + 40][v[i0:i1 + 40]])) if v[i0:i1 + 40].any() else 0.0
        low = [i for i in range(i0, i1) if v[i] and hold - 4 < m[i] < hold - 0.7]
        if len(low) < 4:
            continue
        t = round(low[0] * HOP, 3)
        e["chars"][-1] = (last[0], last[1], t, last[3])
        k = len(e["text"]) + 1
        e["chars"] += [(k + i, t, e["end"], last[3]) for i, c in enumerate(after) if c.isalpha()]
        e["text"] += " " + after
        n += 1
    return n


def own_words(heard, data: dict, aligned: dict, who: dict, stems: dict, lang: str, device: str, plain=None, over: list = (), said: dict | None = None, held: list | None = None) -> dict:
    """
    {MAN: aligned, WOMAN: aligned}: the words of each singer on their own stem, with what they sing out of the lyrics.
    plain: the Heard of the stems as they were separated (who is singing is asked there). Changes who: the words of both that only one of them says, and the new ones.
    """
    import copy
    from duet import BOTH, singing
    aligned = copy.deepcopy(aligned)
    for _, a, _, k in over:                                 # the word ends where the other one comes in
        if k is None:
            continue
        li, wi = k
        w = aligned["lines"][li]["words"][wi]
        for c in w["chars"]:
            c["end"] = min(c["end"], a)
        w["chars"] = [c for c in w["chars"] if c["end"] > c["start"]]
        w["end"] = min(w["end"], a)
    reader = Reader(stems, aligned["model"], device)
    out, dropped, found = {}, {}, {}
    for g in stems:
        x = copy.deepcopy(aligned)
        fixed = {k for k in (said or {}).get(g, ()) if who.get(k) in (g, BOTH)}
        for li, wi in fixed:                                # read there already (duet_said)
            z = x["lines"][li]["words"][wi]
            z["chars"] = [{"i": i, "c": z["text"][i], "start": s, "end": e, "score": sc} for i, s, e, sc in said[g][(li, wi)]]
            z["start"], z["end"] = z["chars"][0]["start"], z["chars"][-1]["end"]
        relocate(x, {k for k, c in who.items() if c in (g, BOTH)}, reader, g, turns(aligned, who) - fixed)
        after_pause(heard, x, who, reader, g)
        read = listen(heard, x, who, reader, g, lang) if LISTEN else (set(), [])
        moved = {(li, wi) for li, line in enumerate(aligned["lines"]) for wi, w in enumerate(line["words"])
                 if w.get("chars") and w["start"] - x["lines"][li]["words"][wi]["start"] > 0.3}
        read[0].update(leaked(heard, x, who, g) | leaked(heard, aligned, who, g) & moved)    # also where it was before it went back
        if LISTEN:
            again(heard, x, who, reader, g, stems[g], *read)
        dropped[g], found[g] = rewrite(heard, x, who, reader, g, lang, singing(plain or heard, data["notes"], who, g), [z[1:3] for z in over if z[0] == g],
                                       read)
        for a, b, m0, m1 in goes_on(heard, x, who, g, dropped[g], found[g], [z[1] for z in over if z[0] == g]):
            if held is not None:
                held.append((g, a, b, m0, m1))
        for e in found[g]:
            if e["text"] == "Ah" and closed(stems[g], 440 * 2 ** ((_own(heard, g)[0] - 69) / 12), e["start"], e["end"]) < CLOSED:
                e["text"] = "Uh" if any(t == "Uh" for _, t in SOUNDS.get(lang, SOUNDS["en"])) else "Ooh"
        for e in found[g]:                                  # an «uh» is where the voice begins, not where its letter is read best
            c = e["chars"]
            i = int(e["start"] / 0.01)
            if e["text"] in SOUND_TEXTS and c and 0 < c[0][1] - e["start"] < 0.8 and not _own(heard, g)[1][max(0, i - 12):max(1, i - 2)].any():
                c[0] = (c[0][0], e["start"], max(c[0][2], e["start"] + 0.02), c[0][3])
        echoes(heard, x, who, dropped[g], found[g], stems[g], g, lang)
        whole(heard, x, aligned, who, reader, g, dropped[g], found[g])
        out[g] = x
    lost = set.intersection(*dropped.values())              # somebody says it
    spans = {li: (min(w["start"] for w in ws), max(w["end"] for w in ws)) for li, line in enumerate(aligned["lines"])
             if (ws := [w for w in line["words"] if w.get("chars")])}
    n_new = len(aligned["lines"])
    for g in stems:
        for li, line in enumerate(out[g]["lines"]):
            for wi, w in enumerate(line["words"]):
                c = who.get((li, wi))
                w.update(part="lead", paren=False)
                if c not in (g, BOTH) or (li, wi) in dropped[g] - lost:
                    w["chars"] = []
    # a word both say at almost the same time is said at the same time (98 % in the official duets)
    a, b = (out[g]["lines"] for g in stems)
    for li, wi in who:
        x, y = a[li]["words"][wi], b[li]["words"][wi]
        if x["chars"] and y["chars"] and 0.05 < abs(x["start"] - y["start"]) < NEAR:
            t = aligned["lines"][li]["words"][wi]["start"]  # where the whole voice has it
            good, other = (x, y) if abs(x["start"] - t) <= abs(y["start"] - t) else (y, x)
            words = [w for w in (b if other is y else a)[li]["words"] if w["chars"]]
            k = next(i for i, w in enumerate(words) if w is other)
            if (not k or words[k - 1]["end"] <= good["start"] + 0.01) and (k + 1 == len(words) or good["end"] <= words[k + 1]["start"] + 0.01 or words[k + 1].get("extra")):
                other.update(chars=copy.deepcopy(good["chars"]), start=good["start"], end=good["end"])
    for g in stems:
        for k in dropped[g] - lost:
            who[k] = next(o for o in stems if o != g)
    extra = sorted(((e, g) for g in stems for e in found[g]), key=lambda z: z[0]["start"])
    for n, (e, g) in enumerate(extra, 1):
        li = e["line"]
        if li not in spans or e["start"] > spans[li][1] + 0.8 or e["end"] < spans[li][0] - 0.8:
            li, n_new = n_new, n_new + 1                    # a phrase of its own
            for o in stems:
                out[o]["lines"].append({"text": e["text"], "words": [], "singer": None})
            spans[li] = (e["start"], e["end"])
        at = 0
        for word in e["text"].split(" "):
            chars = [{"i": i - at, "c": word[i - at], "start": a, "end": b, "score": sc} for i, a, b, sc in e["chars"] if at <= i < at + len(word)]
            at += len(word) + 1
            if not chars:
                continue
            for o in stems:                                 # the same place in both, sung in one
                out[o]["lines"][li]["words"].append({"text": word, "part": "lead", "extra": n, "chars": chars if o == g else [],
                                                     "start": chars[0]["start"], "end": chars[-1]["end"], "score": float(np.mean([c["score"] for c in chars]))})
            who[(li, len(out[g]["lines"][li]["words"]) - 1)] = g
    return out
