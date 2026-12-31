"""
Slides with a slope. YARG joins a «+» to the note before it and draws (and scores) a straight line across the
gap between the two; notes written end to end leave no gap, so the tube jumps like a stair. Here the gap is
opened where the voice really moves from one pitch to the other. No note is added, removed or changes pitch.

1149 Harmonix charts: 76 969 slides, none without a gap (median 52 ms, 80 % in 31–107 ms); in 134 songs of
The Beatles, 64 ms, and 81 % of the slides are of 1 or 2 semitones.

    ease(notes, curve)            one voice, in place → [(where the notes met, slope start, slope end)]
    apply(data, work)             every voice of a vocalai.json: melody, harmonies and the singers of a duet
"""
from __future__ import annotations

import json
from pathlib import Path

import numpy as np

SLOPE = 0.06              # slope (s) where the voice does not tell
EARLY = 0.045             # and how much of it goes before the written change
SLOPE_MIN, SLOPE_MAX = 0.04, 0.12
REACH = 0.06              # how far (s) from the written change the voice is looked at
KEEP = 0.04               # what stays of a note at its own pitch (s), or half of it when shorter
TOUCH = 0.02              # notes closer than this have no slope of their own
SAME = 0.03               # two voices that change this close slide together
CONF, LEVEL_DB = 0.35, -45.0
OCTAVE = 11               # semitones of a jump that is only a slide when the voice goes all the way


class Curve:
    """The sung pitch (midi, NaN when nobody sings) of an f0 json."""

    def __init__(self, f0: dict):
        hz, conf, db = (np.asarray(f0[k], dtype=np.float64) for k in ("hz", "conf", "db"))
        self.hop = float(f0["hop_ms"]) / 1000.0
        sung = (hz > 0) & (conf >= CONF) & (db >= LEVEL_DB)
        self.midi = np.where(sung, 69 + 12 * np.log2(np.maximum(hz, 1e-6) / 440.0), np.nan)

    def goes(self, p: dict, x: dict) -> bool:
        """The voice itself moves as far as the notes say (the octave they are written in does not matter)."""
        a, b = (self.midi[int(n["start"] / self.hop):int(n["end"] / self.hop) + 1] for n in (p, x))
        a, b = a[~np.isnan(a)], b[~np.isnan(b)]
        return len(a) >= 3 and len(b) >= 3 and abs(np.median(b) - np.median(a) - (x["midi"] - p["midi"])) <= 4

    def crossing(self, t: float, low: float, high: float, a: float, b: float) -> tuple[float, float] | None:
        """When the voice leaves pitch a and gets to pitch b, around t and inside [low, high]."""
        i0, i1 = max(0, int(round(low / self.hop))), min(len(self.midi) - 1, int(round(high / self.hop)))
        if i1 - i0 < 2:
            return None
        y = self.midi[i0:i1 + 1]
        r = (y - 12 * np.round((y - (a + b) / 2) / 12) - a) / (b - a)          # 0 = the old pitch, 1 = the new one
        mid = [k for k in range(1, len(r)) if r[k - 1] < 0.5 <= r[k]]          # NaN compares false
        if not mid:
            return None
        k = min(mid, key=lambda q: abs((i0 + q) * self.hop - t))
        s, e = k - 1, k
        while s > 0 and r[s] > 0.2 + 1e-6 and r[s - 1] < r[s]:
            s -= 1
        while e < len(r) - 1 and r[e] < 0.8 - 1e-6 and r[e + 1] > r[e]:
            e += 1
        return (i0 + s) * self.hop, (i0 + e) * self.hop


def is_slide(x: dict) -> bool:
    return str(x.get("text", "")).startswith("+")


def ease(notes: list[dict], curve: Curve | None = None, like: list | None = None) -> list[tuple[float, float, float]]:
    """Opens the slope of every «+» stuck to a note of another pitch. like: the slopes of the voice this one goes
    with (what ease returned for it): a change at the same moment slides at the same time."""
    done = []
    order = sorted(notes, key=lambda x: x["start"])
    for p, x in zip(order, order[1:]):
        t = float(x["start"])
        if not is_slide(x) or p["midi"] == x["midi"] or t - float(p["end"]) >= TOUCH:
            continue
        if abs(p["midi"] - x["midi"]) >= OCTAVE and curve and not curve.goes(p, x):
            continue                               # nobody sings that ramp
        start, end = float(p["start"]), float(x["end"])
        found = min((s for s in like or [] if abs(s[0] - t) <= SAME), key=lambda s: abs(s[0] - t), default=None)
        span = found[1:] if found else curve.crossing(t, max(start, t - REACH), min(end, t + REACH), p["midi"], x["midi"]) if curve else None
        low, high = start + min(KEEP, (t - start) / 2), end - min(KEEP, (end - t) / 2)
        for a, b in filter(None, (span, (t - EARLY, t - EARLY + SLOPE))):
            half = min(max(b - a, SLOPE_MIN), SLOPE_MAX) / 2
            a, b = max((a + b) / 2 - half, low), min((a + b) / 2 + half, high)
            if b - a >= min(SLOPE_MIN, high - low) - 1e-6:
                break
        else:
            a, b = low, high                       # notes so short that the slope is all there is between them
            if b - a > SLOPE:
                a, b = max(low, t - EARLY), min(high, t - EARLY + SLOPE)
        if b - a < 0.005:
            continue
        p["end"], x["start"] = round(a, 3), round(b, 3)
        done.append((t, a, b))
    return done


def _curve(work: Path, *names: str) -> Curve | None:
    for n in names:
        try:
            return Curve(json.loads((work / n).read_text(encoding="utf-8")))
        except (OSError, ValueError, KeyError):
            continue
    return None


def apply(data: dict, work: Path) -> int:
    """Every voice of data, in place; how many slides got their slope. Run it last: it needs the final notes."""
    work = Path(work)
    lead = ease(data.get("notes", []), _curve(work, "f0.json", "f0_lead.json"))
    n = len(lead)
    for h in data.get("harmonies", []):
        n += len(ease(h.get("notes", []), None, lead))
    for v in data.get("duet", []):
        n += len(ease(v.get("notes", []), _curve(work, "f0_male.json" if v.get("who") == "man" else "f0_female.json")))
    data.setdefault("stats", {})["slides"] = n
    return n
