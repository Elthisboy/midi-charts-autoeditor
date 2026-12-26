"""
Repeated patterns in a transcribed part: find them, vote one canonical version and write it back.

Why: the transcription hears every pass of a riff slightly differently — Basic Pitch catches the
second string once and misses it the next time, an onset falls below the threshold, a pitch comes out
an octave off — so the same two bars end up charted three different ways and the chart stops feeling
like the song. The fix is not a better model: it is to notice that those bars ARE the same bars and
to chart them the same, with the version the repetitions agree on.

Nothing here imports the generator: events are duck-typed (`t`, `raw`, `pitches`, `chord`, `ring`)
and new ones are built through the `make_ev` callback, so this module can be tested on its own.
"""
from __future__ import annotations

import bisect
import collections
import statistics
from dataclasses import dataclass, field

SLOTS_PER_BEAT = 4        # a 1/16 grid inside the bar: fine enough for riffs, coarse enough to match
MIN_NOTES_PER_BAR = 2     # fewer than this and there is no pattern to speak of
SAME = 0.62               # two windows are the same pattern from here up
KEEP = 0.55               # a slot is part of the riff when this many repetitions play it
CHORD_SHARE = 0.4         # …and it is a chord when this many of them are heard as one
DROP = 0.25               # an onset fewer passes than this play is noise; above it, it is music
FORCE = 0.5               # rewrite a bar that already looks like the template this much
FORCE_VARIATION = 0.85    # …but the last bar of a phrase is where fills live: leave it alone
PHRASE_BARS = 4


@dataclass
class Group:
    """One pattern and every bar range that plays it."""
    width: int                                   # bars per repetition
    starts: list[int] = field(default_factory=list)
    slots_per_bar: int = 16
    template: dict[int, tuple[int, int, float, float]] = field(default_factory=dict)   # slot → (rel pitch, chord, ring, presence)
    presence: dict[int, float] = field(default_factory=dict)                          # slot → share of passes that play it
    shifts: dict[int, int] = field(default_factory=dict)                               # start bar → semitones
    kind: str = "riff"                           # riff / section
    label: str = ""

    @property
    def reps(self) -> int:
        return len(self.starts)

    @property
    def bars(self) -> int:
        return self.width * len(self.starts)

    def covers(self, bar: int) -> bool:
        return any(s <= bar < s + self.width for s in self.starts)


# ── the grid ─────────────────────────────────────────────────────────────

def _bar_of(ms: float, bars_ms: list[float]) -> int:
    return max(0, min(len(bars_ms) - 2, bisect.bisect_right(bars_ms, ms) - 1))


def cells(evs, bars_ms: list[float], beat_of) -> tuple[dict[int, dict[int, object]], list[int]]:
    """Every onset placed on a 1/16 grid inside its bar: {bar: {slot: event}} plus slots per bar."""
    n = max(0, len(bars_ms) - 1)
    spb = []
    for b in range(n):
        q = beat_of(bars_ms[b + 1]) - beat_of(bars_ms[b]) if b + 1 < len(bars_ms) else 4.0
        spb.append(max(1, int(round(max(0.5, q) * SLOTS_PER_BEAT))))
    out: dict[int, dict[int, object]] = {}
    for e in evs:
        t = getattr(e, "raw", None) or e.t
        b = _bar_of(t, bars_ms)
        if b >= n:
            continue
        slot = int(round((beat_of(t) - beat_of(bars_ms[b])) * SLOTS_PER_BEAT))
        slot = max(0, min(spb[b] - 1, slot))
        out.setdefault(b, {}).setdefault(slot, e)
    return out, spb


def _pattern(grid, spb: list[int], start: int, width: int):
    """A window as {slot inside the window: (pitch, chord)} — pitch 0 when the onset has no pitch."""
    if start + width > len(spb):
        return None
    per = spb[start]
    if any(spb[b] != per for b in range(start, start + width)):
        return None                                  # a time-signature change inside the window
    pat = {}
    for off in range(width):
        for slot, e in grid.get(start + off, {}).items():
            pitch = int(e.pitches[0]) if getattr(e, "pitches", ()) else 0
            pat[off * per + slot] = (pitch, int(getattr(e, "chord", 1) or 1))
    return pat


def _offset(pa, pb, slots) -> int:
    """How many semitones pa sits above pb on the slots they share (0 when nothing can be compared).
    Comparing shapes through this offset, and not through each window's own average pitch, is what
    keeps a riff matching when one pass has a fill in it that drags the average up."""
    diffs = [pa[s][0] - pb[s][0] for s in slots if pa[s][0] and pb[s][0]]
    return int(round(statistics.median(diffs))) if diffs else 0


def _pitch_match(da: int, db: int) -> float:
    if da == db:
        return 1.0
    if (da - db) % 12 == 0:
        return 0.7                                   # one octave off: the model's doing, same note
    return 0.35 if abs(da - db) <= 2 else 0.0


def similar(pa, pb) -> float:
    """How much two windows are the same pattern: rhythm (which slots) and shape (the intervals
    between the notes, so the same riff a fifth up still matches)."""
    if not pa or not pb:
        return 0.0
    ka, kb = set(pa), set(pb)
    rhythm = len(ka & kb) / len(ka | kb)
    common = ka & kb
    if not common:
        return 0.6 * rhythm
    off = _offset(pa, pb, common)
    shape = sum(_pitch_match(pa[s][0] - off, pb[s][0]) for s in common) / len(common)
    return 0.6 * rhythm + 0.4 * shape


def match(ga: "Group", gb: "Group") -> tuple[float, int]:
    """Do two groups (maybe from different stems) play the same riff, and how far apart in pitch?"""
    pa = {s: (v[0], v[1]) for s, v in ga.template.items()}
    pb = {s: (v[0], v[1]) for s, v in gb.template.items()}
    common = set(pa) & set(pb)
    return similar(pa, pb), _offset(pa, pb, common)


# ── finding the patterns ─────────────────────────────────────────────────

def _non_overlapping(starts: list[int], width: int) -> list[int]:
    out: list[int] = []
    for s in sorted(starts):
        if not out or s >= out[-1] + width:
            out.append(s)
    return out


def _vote(pats: list[dict], per: int, width: int):
    """The version the repetitions agree on, slot by slot."""
    reps = len(pats)
    seen = collections.Counter()
    for p in pats:
        seen.update(p.keys())
    ref = pats[0]
    offs = [_offset(p, ref, set(p) & set(ref)) for p in pats]   # every pass in the first one's register
    template, presence = {}, {slot: c / reps for slot, c in seen.items()}
    for slot, c in seen.items():
        if c < KEEP * reps:
            continue
        rels = [p[slot][0] - o for p, o in zip(pats, offs) if slot in p and p[slot][0]]
        chords = [p[slot][1] for p in pats if slot in p]
        if not chords:
            continue
        rel = int(statistics.median(rels)) if rels else 0
        big = [k for k in chords if k > 1]
        chord = max(2, round(statistics.mean(big))) if len(big) >= CHORD_SHARE * len(chords) else 1
        template[slot] = (rel, chord, 0.0, c / reps)
    return template, presence


def find(evs, bars_ms: list[float], beat_of, widths=(4, 2, 1), min_reps: int = 3,
         inside: tuple[int, int] | None = None) -> list[Group]:
    """
    Every pattern that repeats, longest first (a 4-bar riff is preferred over the 1-bar cell inside
    it: the bars it explains are taken out of the running for the shorter widths).
    """
    grid, spb = cells(evs, bars_ms, beat_of)
    n = len(spb)
    lo, hi = inside if inside else (0, n)
    claimed: set[int] = set()
    groups: list[Group] = []
    for width in widths:
        pats: dict[int, dict] = {}
        for w in range(lo, min(hi, n) - width + 1):
            if any(b in claimed for b in range(w, w + width)):
                continue
            p = _pattern(grid, spb, w, width)
            if p is None or len(p) < MIN_NOTES_PER_BAR * width:
                continue
            pats[w] = p
        while pats:
            best: tuple[int, list[int]] | None = None
            for w, p in pats.items():
                partners = [w] + [v for v, q in pats.items() if v != w and similar(p, q) >= SAME]
                sel = _non_overlapping(partners, width)
                if len(sel) < min_reps:
                    continue
                if best is None or len(sel) * width > len(best[1]) * width or \
                   (len(sel) * width == len(best[1]) * width and w < best[0]):
                    best = (w, sel)
            if best is None:
                break
            seed, sel = best
            g = Group(width=width, starts=sel, slots_per_bar=spb[seed])
            g.template, g.presence = _vote([pats[s] for s in sel], spb[seed], width)
            tmpl = {k: (v[0], v[1]) for k, v in g.template.items()}
            for s in sel:
                g.shifts[s] = _offset(pats[s], tmpl, set(pats[s]) & set(tmpl))
            if g.template:
                groups.append(g)
            for s in sel:
                claimed.update(range(s, s + width))
            pats = {w: p for w, p in pats.items() if not any(b in claimed for b in range(w, w + width))}
    groups.sort(key=lambda g: (-g.bars, g.starts[0] if g.starts else 0))
    for i, g in enumerate(groups):
        g.label = f"{g.width} compás" if g.width == 1 else f"{g.width} compases"
    return groups


def groups_from_sections(evs, bars_ms: list[float], beat_of, sections) -> list[Group]:
    """The same machinery one scale up: two verses of the same length are two repetitions of one
    pattern, so the second verse can be charted like the first."""
    grid, spb = cells(evs, bars_ms, beat_of)
    by_class: dict[int, list] = {}
    for s in sections:
        by_class.setdefault(s.cls, []).append(s)
    out: list[Group] = []
    for cls, every in by_class.items():
        if len(every) < 2:
            continue
        bars = min(s.bars for s in every)              # what every occurrence has in common
        group = [s for s in every if s.bars <= bars * 2]
        if bars < PHRASE_BARS or len(group) < 2:
            continue
        starts = _non_overlapping([s.start_bar for s in group], bars)
        if len(starts) < 2:
            continue
        pats = {}
        for s in starts:
            p = _pattern(grid, spb, s, bars)
            if p is not None and len(p) >= MIN_NOTES_PER_BAR * bars:
                pats[s] = p
        if len(pats) < 2:
            continue
        g = Group(width=bars, starts=sorted(pats), slots_per_bar=spb[sorted(pats)[0]], kind="section",
                  label=group[0].name)
        g.template, g.presence = _vote([pats[s] for s in sorted(pats)], g.slots_per_bar, bars)
        tmpl = {k: (v[0], v[1]) for k, v in g.template.items()}
        for s in g.starts:
            g.shifts[s] = _offset(pats[s], tmpl, set(pats[s]) & set(tmpl))
        if g.template:
            out.append(g)
    return out


# ── writing the canonical version back ───────────────────────────────────

@dataclass
class Report:
    groups: int = 0
    reps: int = 0
    bars_forced: int = 0
    bars_left: int = 0
    added: int = 0
    removed: int = 0

    def text(self, what: str = "riff") -> str:
        return (f"{self.groups} patrón(es) de {what}, {self.reps} repeticiones: "
                f"{self.bars_forced} compases igualados, {self.bars_left} dejados como estaban "
                f"(+{self.added} / -{self.removed} ataques)")


def apply(groups: list[Group], evs, bars_ms: list[float], beat_of, ms_of, make_ev,
          phrase_start=None, force: float = FORCE, add_only: bool = False,
          report: Report | None = None):
    """
    Rewrites every repetition with the voted version — bar by bar, and only where that bar already
    looks like the template (`force`). A bar that does not is a real variation and is left exactly as
    transcribed; the last bar of each 4-bar phrase, where the fills live, needs to look almost
    identical (`FORCE_VARIATION`) before it is touched.

    With `add_only` nothing is ever removed: the bar keeps everything it had and only gains what the
    repetitions agree should be there. That is how whole sections are levelled, which differ for real.
    """
    rep = report or Report()
    if not groups:
        return evs, rep
    grid, spb = cells(evs, bars_ms, beat_of)
    rewrite: dict[int, list] = {}
    nudge_cache: dict[tuple, float] = {}

    def nudge(g: "Group", off: int, slot: int) -> float:
        """Where inside its 1/16 slot the other passes really play this note (beats): a swung 8th
        sits on the triplet, 1/12 of a beat before the 16th line it is filed under, and a note the
        vote adds has to land there too or the shuffle turns straight."""
        key = (id(g), off, slot)
        if key not in nudge_cache:
            frac = []
            for st in g.starts:
                e = grid.get(st + off, {}).get(slot)
                if e is not None and st + off < len(bars_ms):
                    frac.append(beat_of(e.t) - beat_of(bars_ms[st + off]) - slot / SLOTS_PER_BEAT)
            nudge_cache[key] = statistics.median(frac) if frac else 0.0
        return nudge_cache[key]

    for g in groups:
        rep.groups += 1
        rep.reps += g.reps
        per = g.slots_per_bar
        for start in g.starts:
            shift = g.shifts.get(start, 0)
            for off in range(g.width):
                bar = start + off
                if bar + 1 >= len(bars_ms) or spb[bar] != per:
                    continue
                want = {s - off * per: (v[0] + shift, v[1]) for s, v in g.template.items() if s // per == off}
                have = {s: (int(e.pitches[0]) if getattr(e, "pitches", ()) else 0,
                            int(getattr(e, "chord", 1) or 1)) for s, e in grid.get(bar, {}).items()}
                if not want:
                    continue
                phrase0 = phrase_start(bar) if phrase_start else 0
                variation = (bar - phrase0) % PHRASE_BARS == PHRASE_BARS - 1
                thr = FORCE_VARIATION if variation else force
                if similar(want, have) < thr:
                    rep.bars_left += 1
                    continue
                base_beat = beat_of(bars_ms[bar])
                fresh = []
                if add_only:
                    fresh.extend(grid.get(bar, {}).values())
                else:
                    # an onset too few passes play is the transcription's doing and goes; one that a
                    # fair number play is music the template simply did not reach, and it stays
                    fresh.extend(e for sl, e in grid.get(bar, {}).items()
                                 if sl not in want and g.presence.get(sl + off * per, 0.0) >= DROP)
                for slot in sorted(want):
                    if add_only and slot in have:
                        continue                      # it is already there, as transcribed
                    pitch, chord = want[slot]
                    old = grid.get(bar, {}).get(slot)
                    t = ms_of(base_beat + slot / SLOTS_PER_BEAT + nudge(g, off, slot))
                    if old is not None and getattr(old, "pitches", ()) and abs(int(old.pitches[0]) - pitch) <= 1:
                        # the vote can promote a strum to a chord, never demote one: when the
                        # transcription did hear several strings at this onset, it heard them
                        old.chord = max(1, chord, int(getattr(old, "chord", 1) or 1))
                        fresh.append(old)
                    else:
                        like = old if old is not None else next(iter(grid.get(bar, {}).values()), None)
                        ring = getattr(old, "ring", 0.0) if old is not None else (getattr(like, "ring", 0.0) if like else 0.0)
                        fresh.append(make_ev(t, (pitch,) if pitch else (), max(1, chord), ring, like))
                        if old is None:
                            rep.added += 1
                if not add_only:
                    kept_old = sum(1 for e in grid.get(bar, {}).values() if any(e is f for f in fresh))
                    rep.removed += max(0, len(have) - kept_old)
                rep.bars_forced += 1
                rewrite[bar] = sorted(fresh, key=lambda e: e.t)
    if not rewrite:
        return evs, rep
    out = []
    for e in evs:
        b = _bar_of(getattr(e, "raw", None) or e.t, bars_ms)
        if b in rewrite:
            continue
        out.append(e)
    for b, fresh in rewrite.items():
        out.extend(fresh)
    out.sort(key=lambda e: (e.t, getattr(e, "pitches", ()) or (0,)))
    return out, rep


def coverage(groups: list[Group], start: int, end: int) -> float:
    """Share of bars [start, end) that some repeated pattern explains — "how riffy" a stretch is."""
    if end <= start:
        return 0.0
    hit = {b for g in groups for s in g.starts for b in range(s, s + g.width) if start <= b < end}
    return len(hit) / (end - start)
