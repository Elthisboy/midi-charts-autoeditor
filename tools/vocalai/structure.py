"""
The song map: bars grouped into sections (intro, verse, pre-chorus, chorus, solo, bridge, outro).

Everything here is plain signal processing on the mix (librosa + scipy + sklearn, all already in the
venv): chroma and MFCC per bar, and three independent cues for where a section begins —

  * novelty: the bar where what comes next stops looking like what came before (Foote),
  * repetition: the spectral/Laplacian clustering of the recurrence graph, which is what notices
    "these sixteen bars are the other chorus",
  * the voice: a charter marks a section where the singing starts after a rest and where it stops.

Measured against the section markers of real charts (bars, ±1): on «Rolling in the Deep» novelty
alone found 6 of 11 boundaries and the clustering 8, together with the voice 9; on AC/DC's «Let There
Be Rock» — a whole song over one riff, 19 marked sections — novelty found 11 and the clustering 3,
so neither cue can be dropped.

No models, no GPU, a couple of seconds per song.
"""
from __future__ import annotations

from dataclasses import dataclass

MIN_BARS = 8             # a section in the middle of the song is at least this long
MIN_BARS_ENDS = 4        # …but an intro or an outro can be half that
PHRASE_BARS = 4          # pop structure: when two cues disagree by a bar, the phrase grid decides
KERNEL_BARS = 8          # half-width of the Foote kernel
NEAR_BARS = 2            # two cues this close are the same boundary
CLASS_SIM = 0.60         # segments this alike are the same kind of section
EMBED_DIMS = 6           # eigenvectors used to compare segments
VOCAL_ON = 0.35          # a section counts as sung when this many of its bars have singing
PRE_BARS = 8             # a sung section this short right before the chorus is the run-up to it
MERGE_SAME = 0.88        # two neighbours this alike were one section split in two


@dataclass
class Section:
    """One stretch of the song: bars [start_bar, end_bar)."""
    start_bar: int
    end_bar: int
    start_ms: float
    end_ms: float
    cls: int = 0             # same number = same kind of section (A/A/B/A…)
    kind: str = "part"       # intro / verse / prechorus / chorus / solo / bridge / outro / part
    name: str = ""           # what the player sees: «verso 2», «coro», «solo»…
    conf: float = 1.0        # how much this segment looks like the rest of its class
    loud: float = 0.0        # mean level (dB)
    vocal: float = 0.0       # share of the section's bars that have singing in them (0–1)
    shift: int = 0           # semitones this occurrence is transposed from the first of its class

    @property
    def bars(self) -> int:
        return self.end_bar - self.start_bar

    def to_json(self) -> dict:
        return {"start_bar": self.start_bar, "end_bar": self.end_bar, "start_ms": round(self.start_ms, 1),
                "end_ms": round(self.end_ms, 1), "cls": self.cls, "kind": self.kind, "name": self.name,
                "conf": round(self.conf, 3), "loud": round(self.loud, 1), "vocal": round(self.vocal, 3),
                "shift": self.shift}


def from_json(rows: list[dict]) -> list[Section]:
    """The map the editor sends back after the user has corrected it."""
    out = []
    for r in rows:
        out.append(Section(int(r["start_bar"]), int(r["end_bar"]), float(r.get("start_ms", 0.0)),
                           float(r.get("end_ms", 0.0)), int(r.get("cls", 0)), str(r.get("kind", "part")),
                           str(r.get("name", "")), float(r.get("conf", 1.0)), float(r.get("loud", 0.0)),
                           float(r.get("vocal", 0.0)), int(r.get("shift", 0))))
    return sorted(out, key=lambda s: s.start_bar)


# ── the bar grid ─────────────────────────────────────────────────────────

def bar_lines(beat_of, ms_of, end_ms: float, signatures: list[tuple[float, float]] | None = None,
              limit: int = 4000) -> list[float]:
    """
    Bar start times (ms) from 0 to past `end_ms`, on the chart's own grid.

    `signatures` is [(quarter_position, quarters_per_bar)] — 4/4 is (0, 4), 6/8 is (0, 3). Without it
    every bar is four quarters, which is what the generator assumed before.
    """
    sigs = sorted(signatures or [(0.0, 4.0)])
    if not sigs or sigs[0][0] > 0:
        sigs.insert(0, (0.0, 4.0))
    out: list[float] = []
    q = 0.0
    while len(out) < limit:
        ms = ms_of(q)
        out.append(ms)
        if ms > end_ms:
            break
        qpb = 4.0
        for pos, per in sigs:
            if pos <= q + 1e-6:
                qpb = per
        q += max(0.25, qpb)
    return out


def quarters_per_bar(bars_ms: list[float], beat_of, bar: int) -> float:
    """How many quarters bar `bar` lasts (so a slot grid can be laid inside it)."""
    if bar + 1 >= len(bars_ms):
        return 4.0
    return max(0.5, beat_of(bars_ms[bar + 1]) - beat_of(bars_ms[bar]))


# ── features ─────────────────────────────────────────────────────────────

def _per_bar(frames, bars_ms: list[float], hop_ms: float, how: str = "mean"):
    """Averages a (features × frames) matrix inside every bar."""
    import numpy as np
    n = len(bars_ms) - 1
    out = np.zeros((frames.shape[0], max(0, n)), dtype=np.float32)
    last = frames.shape[1] - 1
    for i in range(n):
        a = min(last, int(bars_ms[i] / hop_ms))
        b = max(a + 1, min(last + 1, int(bars_ms[i + 1] / hop_ms)))
        seg = frames[:, a:b]
        if seg.shape[1] == 0:
            continue
        out[:, i] = np.median(seg, axis=1) if how == "median" else seg.mean(axis=1)
    return out


def _centre(m, shared: bool = False):
    """Takes out what every bar has in common, so two different sections really do come out as
    different (raw chroma vectors of unrelated parts still correlate at 0.8 and nothing separates
    them). The chroma is centred with one mean for all twelve notes (`shared`) instead of one per
    note: that keeps the matrix unchanged when the music is transposed, which is what lets a chorus a
    tone up still match the other choruses."""
    import numpy as np
    m = np.asarray(m, dtype=np.float32)
    if shared:
        return (m - float(m.mean())) / max(1e-6, float(m.std()))
    mu = m.mean(axis=1, keepdims=True)
    sd = np.maximum(1e-6, m.std(axis=1, keepdims=True))
    return (m - mu) / sd


def _unit(m):
    import numpy as np
    m = np.asarray(m, dtype=np.float32)
    return m / np.maximum(np.linalg.norm(m, axis=0, keepdims=True), 1e-9)


def bar_features(wav, bars_ms: list[float], sr: int = 22050):
    """(chroma, mfcc, loudness_db) per bar — the three things that say "this part again"."""
    import numpy as np
    import librosa
    y, _ = librosa.load(str(wav), sr=sr, mono=True)
    hop = 1024
    hop_ms = hop / sr * 1000.0
    chroma = librosa.feature.chroma_cqt(y=y, sr=sr, hop_length=hop)
    mfcc = librosa.feature.mfcc(y=y, sr=sr, hop_length=hop, n_mfcc=20)[1:]       # 1st = loudness
    rms = librosa.feature.rms(y=y, frame_length=hop * 2, hop_length=hop)
    ch = _per_bar(chroma, bars_ms, hop_ms, "median")
    mf = _per_bar(mfcc, bars_ms, hop_ms)
    lo = 20 * np.log10(_per_bar(rms, bars_ms, hop_ms) + 1e-9)
    return _centre(ch, shared=True), _centre(mf), lo.reshape(-1)


def bar_level(wav, bars_ms: list[float], sr: int = 22050):
    """Loudness (dB) of one stem per bar — used for "who leads here"."""
    import numpy as np
    import librosa
    y, _ = librosa.load(str(wav), sr=sr, mono=True)
    hop = 1024
    rms = librosa.feature.rms(y=y, frame_length=hop * 2, hop_length=hop)
    return 20 * np.log10(_per_bar(rms, bars_ms, hop / sr * 1000.0) + 1e-9).reshape(-1)


def similarity(ch, mf):
    """Bar × bar similarity in [0, 1]: harmony (chroma) and sound (MFCC) together, smoothed along the
    diagonals so a repeated passage shows up as a line and not as a cloud of dots."""
    import numpy as np
    import librosa
    a, b = _unit(ch), _unit(mf)
    s = 0.6 * (a.T @ a) + 0.4 * (b.T @ b)
    if s.shape[0] >= 8:
        try:
            s = librosa.segment.path_enhance(s, n=min(7, s.shape[0] // 2 * 2 - 1), window="hann")
        except Exception:      # noqa: BLE001  (a very short song: the plain matrix is fine)
            pass
    lo, hi = float(s.min()), float(s.max())        # stretched to 0–1: two parts of one mix are never
    return (s - lo) / max(1e-9, hi - lo)           # far apart in absolute terms


# ── cue 1: novelty ───────────────────────────────────────────────────────

def _kernel(half: int):
    """Foote's checkerboard: + inside each half, − between them, tapered."""
    import numpy as np
    g = np.outer(np.hanning(2 * half), np.hanning(2 * half)).astype(np.float32)
    k = np.ones((2 * half, 2 * half), dtype=np.float32)
    k[:half, half:] = -1.0
    k[half:, :half] = -1.0
    return k * g


def _novelty(s, half: int = KERNEL_BARS):
    """
    How different what comes after a bar is from what came before. Near the ends the kernel shrinks
    but stays symmetric — a lopsided kernel is all novelty by itself and swamps the real boundaries
    once the curve is normalised, and skipping those bars would hide a 4-bar intro.
    """
    import numpy as np
    n = s.shape[0]
    half = max(2, min(half, n // 3 or 2))
    kernels = {h: _kernel(h) for h in range(2, half + 1)}
    nov = np.zeros(n, dtype=np.float32)
    for i in range(n):
        h = min(half, i, n - i)
        if h < 2:
            continue
        k = kernels[h]
        blk = s[i - h:i + h, i - h:i + h]
        if blk.shape != k.shape:
            continue
        nov[i] = float((blk * k).sum()) / k.size
    nov = nov - float(nov.min())
    return nov / max(1e-9, float(nov.max()))


def novelty_peaks(nov) -> list[int]:
    import librosa
    try:
        return [int(x) for x in librosa.util.peak_pick(nov, pre_max=3, post_max=3, pre_avg=6,
                                                       post_avg=6, delta=0.05, wait=MIN_BARS)]
    except Exception:    # noqa: BLE001
        return []


# ── cue 2: repetition ────────────────────────────────────────────────────

def _graph(ch, mf):
    """
    librosa's structure graph: what repeats (the recurrence matrix) plus what is next to what (the
    path matrix), balanced the way McFee & Ellis do it, as a Laplacian eigenbasis. Bars that belong
    to the same kind of section end up near each other in that basis.
    """
    import numpy as np
    import librosa
    import scipy.linalg
    import scipy.sparse.csgraph
    from scipy.ndimage import median_filter
    rec = librosa.segment.recurrence_matrix(ch, width=3, mode="affinity", metric="cosine", sym=True)
    rec = librosa.segment.path_enhance(rec, 9)
    n = rec.shape[0]
    d = np.sum(np.diff(mf, axis=1) ** 2, axis=0)
    path = np.exp(-d / (float(np.median(d)) or 1.0))
    nxt = np.zeros((n, n), dtype=float)
    i = np.arange(n - 1)
    nxt[i, i + 1] = path
    nxt[i + 1, i] = path
    dp, dr = nxt.sum(1), rec.sum(1)
    mu = dp.dot(dp + dr) / max(1e-9, float(np.sum((dp + dr) ** 2)))
    lap = scipy.sparse.csgraph.laplacian(mu * rec + (1 - mu) * nxt, normed=True)
    _, vecs = scipy.linalg.eigh(lap)
    return median_filter(vecs, size=(9, 1))


def _cluster_bars(vecs, k: int):
    import numpy as np
    from sklearn.cluster import KMeans
    x = vecs[:, :k]
    x = x / (np.linalg.norm(x, axis=1, keepdims=True) + 1e-9)
    return KMeans(n_clusters=k, n_init=20, random_state=0).fit_predict(x), x


def _changes(labels) -> list[int]:
    return [i for i in range(1, len(labels)) if labels[i] != labels[i - 1]]


def repetition_changes(vecs, support: list[int]) -> list[int]:
    """
    Where the clustering says one kind of section ends. How many classes to look for is not known in
    advance, so every k from 4 to 9 is tried and the one whose boundaries agree best with the other
    cues (and whose classes come back the most) wins — no ground truth needed.
    """
    if vecs is None:
        return []
    best, out = -1.0, []
    for k in range(4, 10):
        if k >= vecs.shape[0]:
            break
        try:
            labels, _ = _cluster_bars(vecs, k)
        except Exception:  # noqa: BLE001
            continue
        changes = _changes(labels)
        if not changes:
            continue
        agree = sum(1 for c in changes if support and min(abs(c - s) for s in support) <= NEAR_BARS)
        reps = len(changes) + 1 - len(set(labels))
        score = agree / len(changes) + 0.05 * reps
        if score > best:
            best, out = score, changes
    return out


# ── putting the cues together ────────────────────────────────────────────

def voice_changes(voc, gap_bars: int = 2) -> list[int]:
    """Bars where the singing starts after a rest and where it stops for one: what a charter marks."""
    if voc is None:
        return []
    on = [v > 0.1 for v in voc]
    out = []
    for i in range(1, len(on)):
        if on[i] and not any(on[max(0, i - gap_bars):i]):
            out.append(i)
        elif not on[i] and on[i - 1] and not any(on[i:i + gap_bars]):
            out.append(i)
    return sorted(set(out))


def _runs_near(xs: list[int]) -> list[list[int]]:
    groups: list[list[int]] = []
    for x in xs:
        if groups and x - groups[-1][-1] <= NEAR_BARS:
            groups[-1].append(x)
        else:
            groups.append([x])
    return groups


def _dedupe(cands: list[int], nov, n: int) -> list[int]:
    """Two cues a bar apart are one boundary: keep the one on the 4-bar phrase grid, and failing that
    the one the novelty curve likes best."""
    out: list[int] = []
    for group in _runs_near(sorted(set(c for c in cands if 0 < c < n))):
        pool = [c for c in group if c % PHRASE_BARS == 0] or group
        out.append(max(pool, key=lambda c: (float(nov[c]) if c < len(nov) else 0.0, -c)))
    return out


def _merge_short(bounds: list[int], n: int) -> list[int]:
    """Drops boundaries that would leave a section too short to be one (the ends may be shorter)."""
    out = [0]
    for b in bounds:
        if b <= out[-1] or n - b < MIN_BARS_ENDS:
            continue
        if b - out[-1] < (MIN_BARS_ENDS if len(out) == 1 else MIN_BARS):
            continue
        out.append(b)
    return out


# ── labels ───────────────────────────────────────────────────────────────

def _profile(ch, mf, a: int, b: int, rows: int = 8):
    """A fixed-size fingerprint of bars [a, b) so sections of different length can be compared."""
    import numpy as np
    idx = np.linspace(a, b - 1, rows)
    def take(m):
        return np.stack([m[:, int(round(i))] for i in idx], axis=1)
    return _unit(take(ch)), _unit(take(mf))


def _pair(pa, pb) -> tuple[float, int]:
    """Similarity of two fingerprints and the transposition that gets it (a chorus a tone up is still
    the chorus: the chroma is compared over all 12 rotations)."""
    import numpy as np
    cha, mfa = pa
    chb, mfb = pb
    best, shift = -1.0, 0
    for k in range(12):
        v = float((cha * np.roll(chb, k, axis=0)).sum()) / cha.shape[1]
        if v > best:
            best, shift = v, k
    tim = float((mfa * mfb).sum()) / mfa.shape[1]
    return 0.6 * best + 0.4 * tim, (shift if shift <= 6 else shift - 12)


def _embed_sim(vecs, segs):
    """How alike two segments are in the structure graph: the direction their bars point to in the
    Laplacian eigenbasis. This is what notices that two choruses are the same thing even when one is
    mixed louder than the other."""
    import numpy as np
    if vecs is None:
        return None
    x = vecs[:, :EMBED_DIMS]
    x = x / (np.linalg.norm(x, axis=1, keepdims=True) + 1e-9)
    cent = np.stack([x[a:b].mean(0) for a, b in segs])
    cent = cent / (np.linalg.norm(cent, axis=1, keepdims=True) + 1e-9)
    return np.clip(cent @ cent.T, 0.0, 1.0)


def classify(segs: list[tuple[int, int]], ch, mf, vecs=None) -> tuple[list[int], list[float], list[int]]:
    """Groups the segments into classes (A/A/B/A…) and says how transposed each one is. The graph does
    the grouping and the fingerprints add the transposed repeats it cannot see."""
    import numpy as np
    from scipy.cluster.hierarchy import fcluster, linkage
    from scipy.spatial.distance import squareform
    profs = [_profile(ch, mf, a, b) for a, b in segs]
    n = len(profs)
    if n == 1:
        return [0], [1.0], [0]
    emb = _embed_sim(vecs, segs)
    sim = np.zeros((n, n), dtype=np.float64)
    shifts = np.zeros((n, n), dtype=int)
    for i in range(n):
        for j in range(i + 1, n):
            prof, sh = _pair(profs[i], profs[j])
            v = max(0.0, prof) if emb is None else 0.7 * float(emb[i, j]) + 0.3 * max(0.0, prof)
            sim[i, j] = sim[j, i] = v
            shifts[i, j], shifts[j, i] = sh, -sh
    dist = np.clip(1.0 - sim, 0.0, 2.0)
    np.fill_diagonal(dist, 0.0)
    labels = [int(l) - 1 for l in fcluster(linkage(squareform(dist, checks=False), method="average"),
                                           t=1.0 - CLASS_SIM, criterion="distance")]
    conf, shift = [], []
    for i, l in enumerate(labels):
        mates = [j for j, m in enumerate(labels) if m == l and j != i]
        conf.append(1.0 if not mates else float(1.0 - np.mean([dist[i, j] for j in mates])))
        first = min(j for j, m in enumerate(labels) if m == l)
        shift.append(int(shifts[first, i]) if first != i else 0)
    return labels, conf, shift


def _merge_same(segs, labels, conf, shifts, ch, mf):
    """Two neighbours of the same class that are nearly identical were one section cut in two by two
    cues firing in almost the same place — put them back together."""
    i = 0
    while i + 1 < len(segs):
        (a, b), (c, d) = segs[i], segs[i + 1]
        if labels[i] == labels[i + 1] and b == c and (d - a) <= 48 and \
           _pair(_profile(ch, mf, a, b), _profile(ch, mf, c, d))[0] >= MERGE_SAME:
            segs[i] = (a, d)
            for lst in (labels, conf, shifts):
                del lst[i + 1]
            del segs[i + 1]
            continue
        i += 1
    return segs, labels, conf, shifts


# ── names ────────────────────────────────────────────────────────────────

ES = {"intro": "intro", "verse": "verso", "prechorus": "pre-coro", "chorus": "coro", "solo": "solo",
      "bridge": "puente", "outro": "outro", "part": "parte"}
LETTERS = "BCDEFGHI"


def name_sections(secs: list[Section], lead: list[float] | None = None) -> None:
    """
    Turns the classes into names a person recognises, with rules instead of guesses: the loudest sung
    class that comes back is the chorus; a short class that keeps landing right before it is the
    pre-chorus; the sung class that is left is the verse; an instrumental stretch is the solo when the
    lead stem is loud there and a bridge when it is not; the first and last sections without voice are
    the intro and the outro. Anything else keeps a letter («parte B»).
    """
    import numpy as np
    if not secs:
        return
    order = sorted(secs, key=lambda s: s.start_bar)
    classes: dict[int, list[Section]] = {}
    for s in order:
        classes.setdefault(s.cls, []).append(s)
    mid = float(np.median([s.loud for s in order]))
    sung = {c: float(np.mean([s.vocal for s in g])) for c, g in classes.items()}
    kind: dict[int, str] = {}

    def chorus_score(c: int) -> float:
        g = classes[c]
        if sung[c] < VOCAL_ON:
            return -1.0
        return (min(4, len(g)) + (float(np.mean([s.loud for s in g])) - mid) * 0.35 + sung[c] * 1.5
                + sum(s.bars for s in g) / 64.0)
    ranked = sorted(classes, key=chorus_score, reverse=True)
    if ranked and chorus_score(ranked[0]) > 0:
        cand = ranked[0]
        occ = [i for i, s in enumerate(order) if s.cls == cand]
        back = sum(1 for i in occ if i > 0 and order[i - 1].cls != cand and order[i - 1].vocal >= VOCAL_ON)
        if back >= max(1, round(len(occ) * 0.4)):
            kind[cand] = "chorus"

    lead = list(lead or [])
    lead_mid = float(np.median([x for x in lead if x > -60])) if lead else None
    # every other section is named by what it does, which is how a charter writes them: sung blocks
    # are verses, instrumental ones are the intro, a solo, a bridge or the outro
    for i, s in enumerate(order):
        if s.cls in kind:
            s.kind = kind[s.cls]
            continue
        if s.vocal >= VOCAL_ON:
            nxt = order[i + 1] if i + 1 < len(order) else None
            prev = order[i - 1] if i > 0 else None
            run_up = (nxt is not None and kind.get(nxt.cls) == "chorus" and prev is not None
                      and prev.vocal >= VOCAL_ON and kind.get(prev.cls) != "chorus"
                      and (s.bars <= PRE_BARS or s.bars <= prev.bars * 0.75))
            s.kind = "prechorus" if run_up else "verse"
            continue
        if i == 0:
            s.kind = "intro"
            continue
        if i == len(order) - 1:
            s.kind = "outro"
            continue
        if lead_mid is not None and s.bars >= MIN_BARS_ENDS:
            here = [lead[b] for b in range(s.start_bar, min(s.end_bar, len(lead)))]
            if here and float(np.mean(here)) >= lead_mid - 1.0:
                s.kind = "solo"
                continue
        s.kind = "bridge"
    if not kind and not any(s.vocal >= VOCAL_ON for s in order):   # no voice anywhere: letters, nothing
        # is made up (with voice but no chorus found, every sung section is simply a verse)
        letter_of: dict[int, str] = {}
        letters = iter(LETTERS)
        for s in order:
            if s.kind in ("verse", "part"):
                letter_of.setdefault(s.cls, next(letters, "Z"))
                s.kind = "part"
    else:
        letter_of = {}
    counts: dict[str, int] = {}
    for s in order:
        counts[s.kind] = counts.get(s.kind, 0) + 1
    seen: dict[str, int] = {}
    for s in order:
        seen[s.kind] = seen.get(s.kind, 0) + 1
        base = ES.get(s.kind, s.kind)
        if s.kind == "part":
            s.name = f"parte {letter_of.get(s.cls, 'B')}"
            if counts["part"] > len(set(letter_of.values())):
                s.name += f" {seen[s.kind]}"          # two sections cannot share a marker name
        else:
            s.name = base if counts[s.kind] == 1 else f"{base} {seen[s.kind]}"


# ── the whole thing ──────────────────────────────────────────────────────

def analyze(mix_wav, bars_ms: list[float], vocal_spans: list[tuple[float, float]] | None = None,
            vocal_wav=None, lead_wav=None, sr: int = 22050) -> list[Section]:
    """
    The song map. `bars_ms` comes from the chart's grid; voice is taken from the chart's own vocal
    phrases when it has them (free and exact) and from the separated vocal stem otherwise.
    """
    import numpy as np
    n_bars = max(0, len(bars_ms) - 1)
    if n_bars < MIN_BARS_ENDS * 3:
        return []
    ch, mf, loud = bar_features(mix_wav, bars_ms, sr)
    n = ch.shape[1]
    voc = _vocal_per_bar(bars_ms, vocal_spans, vocal_wav, sr)
    nov = _novelty(similarity(ch, mf))
    cues = sorted(set(novelty_peaks(nov)) | set(voice_changes(voc)))
    try:
        vecs = _graph(ch, mf)
    except Exception:          # noqa: BLE001  (a tiny song: the other two cues carry it)
        vecs = None
    cues = sorted(set(cues) | set(repetition_changes(vecs, cues)))
    bounds = _merge_short(_dedupe(cues, nov, n), n)
    segs = [(bounds[i], bounds[i + 1] if i + 1 < len(bounds) else n) for i in range(len(bounds))]
    segs = [(a, b) for a, b in segs if b > a]
    if not segs:
        return []
    labels, conf, shift = classify(segs, ch, mf, vecs)
    segs, labels, conf, shift = _merge_same(list(segs), list(labels), list(conf), list(shift), ch, mf)
    out: list[Section] = []
    for i, (a, b) in enumerate(segs):
        out.append(Section(a, b, bars_ms[a], bars_ms[min(b, len(bars_ms) - 1)], labels[i],
                           conf=conf[i], shift=shift[i],
                           loud=float(np.mean(loud[a:b])) if b > a else -99.0,
                           vocal=float(np.mean(voc[a:b] > 0.08)) if voc is not None and b > a else 0.0))
    name_sections(out, list(bar_level(lead_wav, bars_ms, sr)) if lead_wav is not None else None)
    return out


def _vocal_per_bar(bars_ms: list[float], spans, vocal_wav, sr: int):
    """Share of each bar that has voice in it (1 = sung all through)."""
    import numpy as np
    n = len(bars_ms) - 1
    if spans:
        out = np.zeros(n, dtype=np.float32)
        for i in range(n):
            a, b = bars_ms[i], bars_ms[i + 1]
            cov = sum(max(0.0, min(b, e) - max(a, s_)) for s_, e in spans)
            out[i] = min(1.0, cov / max(1.0, b - a))
        return out
    if vocal_wav is None:
        return None
    db = bar_level(vocal_wav, bars_ms, sr)
    quiet, loud = float(np.percentile(db, 20)), float(np.percentile(db, 90))
    if loud - quiet < 6:                       # no real voice in the stem
        return np.zeros(n, dtype=np.float32)
    return np.clip((db - (quiet + 4)) / max(4.0, loud - quiet - 8), 0, 1).astype(np.float32)


def phrase_start_fn(secs: list[Section]):
    """Bar where the phrase grid of a section starts — the riff voting needs it to know which bar is
    the "fourth bar", the one where the fills live."""
    starts = sorted(s.start_bar for s in secs) or [0]

    def of(bar: int) -> int:
        out = starts[0]
        for s in starts:
            if s <= bar:
                out = s
            else:
                break
        return out
    return of


def map_text(secs: list[Section]) -> str:
    """One line for the log: «intro 1-8, verso 9-24, coro 25-40…» (bars 1-based, for people)."""
    return ", ".join(f"{s.name} {s.start_bar + 1}-{s.end_bar}" for s in secs)
