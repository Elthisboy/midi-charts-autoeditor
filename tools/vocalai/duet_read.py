"""
What a singer really says on their own stem, word by word and when (used by duet_words): the letters heard there,
read with the words of the lyrics around. They answer each other: «down by the lake» a second and a half
after her «down by the lake», over her «we wait for rain». The lyrics have it once, so both cannot be given
the same words at the same time.
"""
from __future__ import annotations

import numpy as np

FRAME = 0.02
# nats. LETTER: what a letter is worth (in a blurred voice the «nothing» of the model wins every frame); HOME: a word where
# the lyrics have it; JUMP: to start saying another piece of the lyrics; SOUND: an «oh»; chosen on 8 duets (tools/bench/duets.py)
LETTER, HOME, JUMP, SOUND = 4.0, 1.0, 8.0, 8.0
NEAR, BEFORE, AFTER = 0.35, 6.0, 1.0       # s: a word is at home this near its time; an echo comes up to BEFORE s later, AFTER s earlier


def read(lp: np.ndarray, t0: float, words: list, sounds: list, blank: int, live: np.ndarray, par=None) -> list:
    """
    lp [frames, letters]: the emissions from t0 on. words [(start, letter ids, home?)] of the lyrics around, in order;
    sounds [letter ids]. live: the frames where this singer sounds (no word starts elsewhere).
    → [(index in words, or len(words) + index in sounds, [(frame of each letter: first, last)], score)]
    """
    letter, home, jump, sound = par or (LETTER, HOME, JUMP, SOUND)
    items = [w[1] for w in words] + list(sounds)
    n_w, n = len(words), len(items)
    T = len(lp)
    # states: 0 = silence; then for each item: letter, blank, letter, … letter, blank
    first, last, tok = [], [], [blank]
    for ids in items:
        first.append(len(tok))
        for k in ids:
            tok += [k, blank]
        last.append(len(tok) - 1)
    first, last, tok = np.array(first), np.array(last), np.array(tok)
    S = len(tok)
    is_letter = np.zeros(S, bool)
    for f, e in zip(first, last):
        is_letter[f:e:2] = True
    start = np.zeros(S, bool)
    start[first] = True
    # a letter after a letter without a blank, if they are different
    skip = np.zeros(S, bool)
    for f, e in zip(first, last):
        for s in range(f + 2, e, 2):
            skip[s] = tok[s] != tok[s - 2]
    w_start = np.array([w[0] for w in words]) if n_w else np.zeros(0)
    at_home = np.array([w[2] for w in words], bool) if n_w else np.zeros(0, bool)
    # from the item of the row to the one of the column
    cost = np.full((n, n), -jump)
    cost[:, n_w:] = -sound
    ahead = np.zeros((n, n_w), bool)
    for i in range(n):
        ahead[i] = np.arange(n_w) > i if i < n_w else True
    for i in range(n_w - 1):
        cost[i, i + 1] = 0.0                                # the next word of the lyrics goes on for free
    begin0 = np.concatenate([np.full(n_w, -jump), np.full(n - n_w, -sound)])
    E = lp[:, tok]
    D = np.full(S, -1e9)
    D[0] = 0.0
    back = np.zeros((T, S), np.int32)
    idx = np.arange(S)
    for t in range(T):
        now = t0 + t * FRAME
        best, frm = D.copy(), idx.copy()
        a = np.concatenate([[-1e9], D[:-1]])
        a[start] = -1e9
        a[0] = -1e9
        m = (a > best)
        best[m], frm[m] = a[m], idx[m] - 1
        a = np.concatenate([[-1e9, -1e9], D[:-2]])
        m = skip & (a > best)
        best[m], frm[m] = a[m], idx[m] - 2
        # into a word, from the last letter of another or the blank after it (where it waits, so a word at home is not said twice:
        # the home bonus is only for going forward in the lyrics)
        ex = np.maximum(D[last], D[last - 1])
        ex_s = np.where(D[last] >= D[last - 1], last, last - 1)
        gain = cost.copy()
        begin = begin0.copy()
        if n_w:
            d = now - w_start
            h = at_home & (np.abs(d) < NEAR)
            gain[:, :n_w] = np.where(h & ahead, np.maximum(gain[:, :n_w], 0.0) + home, gain[:, :n_w])
            begin[:n_w] = np.where(h, home, begin[:n_w])
            out_of = (d > BEFORE) | (d < -AFTER)
            gain[:, :n_w][:, out_of] = -1e9
            begin[:n_w][out_of] = -1e9
        M = ex[:, None] + gain
        k = M.argmax(0)
        c, c_s = M[k, np.arange(n)], ex_s[k]
        m = D[0] + begin > c
        c, c_s = np.where(m, D[0] + begin, c), np.where(m, 0, c_s)
        if not live[t]:
            c[:] = -1e9
        m = c > best[first]
        best[first[m]], frm[first[m]] = c[m], c_s[m]
        new = (frm != idx) & is_letter
        D = best + E[t] + letter * new
        back[t] = frm
    s = 0 if D[0] >= D[last].max() else int(last[D[last].argmax()])
    path = np.zeros(T, np.int32)
    for t in range(T - 1, -1, -1):
        path[t] = s
        s = back[t, s]
    out, item = [], np.searchsorted(first, path, side="right") - 1
    t = 0
    while t < T:
        if path[t] == 0:
            t += 1
            continue
        i = item[t]
        z = t
        while z + 1 < T and path[z + 1] != 0 and item[z + 1] == i and path[z + 1] >= path[z]:
            z += 1
        spans = []
        for q in range(first[i], last[i], 2):
            f = t + np.flatnonzero(path[t:z + 1] == q)
            spans.append((int(f[0]), int(f[-1])))
        out.append((int(i), spans, float(np.mean([lp[a:b + 1, tok[q]].mean() for (a, b), q in zip(spans, range(first[i], last[i], 2))]))))
        t = z + 1
    return out
