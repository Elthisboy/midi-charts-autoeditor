"""
Hints the user writes in the lyrics, as comment lines (the aligner skips every line that starts with //):

    // rango: Sol2-Do4         the lead singer's range (Do4 = C4 = middle C); or a voice type:
    // rango: tenor            bajo, barítono, tenor, contralto, mezzo, soprano
    // V2: arriba              the second voice sings above the lead (arriba / encima / aguda / above)
    // V3: abajo               the third one below (abajo / debajo / grave / below)
    // armonías: arriba        both harmonies above

They do not retrain anything: they weigh what the models hear. A note outside the range, or a harmony on
the wrong side of the melody, has to be much more likely than the alternatives to stay.

Bench (tools/bench/hints_exp.py, hints taken from the official charts): the direction lifts V2 notes F1
0.351 → 0.379 over 5 songs (When I'm Gone 0.31 → 0.45); the range lifts the right octave of the melody
0.745 → 0.753 over 7 (AC/DC 0.645 → 0.700). The key («// tono: La menor») was tried too and does not
help — melody 0.677 → 0.669, V2 0.351 → 0.348 — so it is parsed but weighs nothing (W_KEY = 1).
"""
from __future__ import annotations

import os
import re
import unicodedata

NOTE_PC = {"c": 0, "d": 2, "e": 4, "f": 5, "g": 7, "a": 9, "b": 11,
           "do": 0, "re": 2, "mi": 4, "fa": 5, "sol": 7, "la": 9, "si": 11}

# typical ranges (MIDI) for someone who knows the voice type but not the notes
VOICE_TYPES = {"bajo": (40, 64), "bass": (40, 64), "baritono": (43, 67), "baritone": (43, 67),
               "tenor": (48, 72), "contralto": (53, 77), "alto": (53, 77), "mezzo": (57, 81),
               "mezzosoprano": (57, 81), "soprano": (60, 84)}

UP = ("arriba", "encima", "aguda", "agudo", "alta", "alto", "above", "up", "high", "higher", "sobre")
DOWN = ("abajo", "debajo", "grave", "baja", "bajo", "below", "down", "low", "lower", "bajo la")

MAJOR = (0, 2, 4, 5, 7, 9, 11)
MINOR = (0, 2, 3, 5, 7, 8, 10, 11)        # natural minor + the raised 7th (harmonic minor is everywhere in pop)

# how much a note against a hint is worth (bench: tools/bench/hints_exp.py)
W_KEY = 1.0           # measured: no help (0.5 lowered the melody F1 by 0.008)
W_RANGE = 0.05
W_DIR = 0.1
W_UNISON = 0.5


def _plain(s: str) -> str:
    s = "".join(c for c in unicodedata.normalize("NFD", s) if unicodedata.category(c) != "Mn")
    return s.lower().replace("♯", "#").replace("♭", "b").strip()


_NOTE_RE = r"(do|re|mi|fa|sol|la|si|[a-g])\s*(#|b|sostenido|bemol)?"


def parse_note(s: str) -> tuple[int, int | None] | None:
    """«Sol2» / «G2» / «F#3» / «Sib» → (pitch class, octave or None)."""
    m = re.fullmatch(_NOTE_RE + r"\s*(-?\d)?", _plain(s))
    if not m:
        return None
    pc = NOTE_PC[m.group(1)]
    acc = m.group(2) or ""
    pc = (pc + (1 if acc in ("#", "sostenido") else -1 if acc in ("b", "bemol") else 0)) % 12
    return pc, (int(m.group(3)) if m.group(3) is not None else None)


def midi_of(s: str) -> int | None:
    n = parse_note(s)
    if not n or n[1] is None:
        return None
    return 12 * (n[1] + 1) + n[0]


def parse_key(s: str) -> tuple[int, bool] | None:
    """«La menor» / «Am» / «A minor» / «Do# mayor» / «F#» → (tonic pitch class, minor)."""
    t = _plain(s)
    m = re.fullmatch(_NOTE_RE + r"\s*(m|min|minor|menor|mayor|major|maj|M)?", t)
    if not m:
        return None
    pc = parse_note(m.group(1) + (m.group(2) or ""))
    if pc is None:
        return None
    mode = m.group(3) or ""
    return pc[0], mode in ("m", "min", "minor", "menor")


def parse_range(s: str) -> tuple[int, int] | None:
    t = _plain(s).replace(" a ", "-").replace("–", "-").replace("—", "-")
    t = t.replace(" to ", "-")
    if t.replace("-", "").replace(" ", "") in VOICE_TYPES:
        return VOICE_TYPES[t.replace("-", "").replace(" ", "")]
    parts = [p for p in re.split(r"\s*-\s*|\s+", t) if p]
    # «Sol2-Do4», «sol 2 - do 4»: glue a lone octave to its note
    glued = []
    for p in parts:
        if re.fullmatch(r"-?\d", p) and glued:
            glued[-1] += p
        else:
            glued.append(p)
    if len(glued) != 2:
        return None
    a, b = midi_of(glued[0]), midi_of(glued[1])
    if a is None or b is None:
        return None
    return (a, b) if a <= b else (b, a)


def _direction(s: str) -> str | None:
    t = _plain(s)
    if any(re.search(rf"\b{w}\b", t) for w in UP):
        return "up"
    if any(re.search(rf"\b{w}\b", t) for w in DOWN):
        return "down"
    return None


def parse_hints(text: str) -> dict:
    """{"key": (pc, minor) | None, "range": (lo, hi) | None, "dir": {2: "up"|"down", 3: …}} from the
    // lines of the lyrics. Unknown lines are plain comments."""
    out: dict = {"key": None, "range": None, "dir": {}}
    for raw in (text or "").splitlines():
        line = raw.strip()
        if not line.startswith("//"):
            continue
        m = re.match(r"//\s*([^:=]+?)\s*[:=]\s*(.+)$", line)
        if not m:
            continue
        name, value = _plain(m.group(1)), m.group(2).strip()
        if name in ("tono", "tonalidad", "key", "escala"):
            out["key"] = parse_key(value) or out["key"]
        elif name in ("rango", "range", "registro", "voz", "voice"):
            out["range"] = parse_range(value) or out["range"]
        elif name in ("v2", "voz 2", "armonia 1", "harm2", "segunda voz"):
            d = _direction(value)
            if d:
                out["dir"][2] = d
        elif name in ("v3", "voz 3", "armonia 2", "harm3", "tercera voz"):
            d = _direction(value)
            if d:
                out["dir"][3] = d
        elif name in ("armonia", "armonias", "harmony", "harmonies", "coros"):
            d = _direction(value)
            if d:
                out["dir"][2] = out["dir"][3] = d
    return out


def any_hint(h: dict | None) -> bool:
    """Whether the hints change anything (the key only when it has a weight)."""
    return bool(h and ((h.get("key") and weights()[0] != 1) or h.get("range") or h.get("dir")))


def describe(h: dict) -> str:
    names = ["Do", "Do#", "Re", "Mib", "Mi", "Fa", "Fa#", "Sol", "Lab", "La", "Sib", "Si"]
    out = []
    if h.get("key") and weights()[0] != 1:
        pc, minor = h["key"]
        out.append(f"tono {names[pc]} {'menor' if minor else 'mayor'}")
    if h.get("range"):
        lo, hi = h["range"]
        out.append(f"rango {names[lo % 12]}{lo // 12 - 1}–{names[hi % 12]}{hi // 12 - 1}")
    for v, d in sorted(h.get("dir", {}).items()):
        out.append(f"V{v} {'arriba' if d == 'up' else 'abajo'}")
    return ", ".join(out)


def sig(h: dict | None) -> str:
    """For the caches: the same hints give the same notes."""
    if not any_hint(h):
        return ""
    return f"k{h.get('key')}r{h.get('range')}d{sorted(h.get('dir', {}).items())}w{weights()}"


def weights() -> tuple[float, float, float]:
    """(key, range, direction) — MLE_HINT_W overrides them for the bench."""
    if os.environ.get("MLE_HINT_W"):
        k, r, d = (float(z) for z in os.environ["MLE_HINT_W"].split(","))
        return k, r, d
    return W_KEY, W_RANGE, W_DIR


def in_key(midi: int, key) -> bool:
    if not key:
        return True
    pc, minor = key
    return (midi - pc) % 12 in (MINOR if minor else MAJOR)


def pitch_weights(lo_midi: int, n: int, h: dict | None, use_range: bool = True):
    """A weight per sung pitch class lo_midi .. lo_midi + n - 1 (the models' 1..49 classes)."""
    import numpy as np
    w = np.ones(n, np.float32)
    if not h:
        return w
    wk, wr, _ = weights()
    for i in range(n):
        m = lo_midi + i
        if h.get("key") and not in_key(m, h["key"]):
            w[i] *= wk
        if use_range and h.get("range") and not (h["range"][0] <= m <= h["range"][1]):
            w[i] *= wr
    return w


def side_weights(lo_midi: int, n: int, lead_midi: int, direction: str | None):
    """A harmony against the melody: the wrong side of the lead note counts much less, unison a bit less."""
    import numpy as np
    w = np.ones(n, np.float32)
    if not direction or not lead_midi:
        return w
    _, _, wd = weights()
    for i in range(n):
        m = lo_midi + i
        if m == lead_midi:
            w[i] = W_UNISON
        elif (direction == "up") != (m > lead_midi):
            w[i] = wd
    return w


def fold_into_range(notes: list[dict], rng: tuple[int, int] | None) -> int:
    """Notes an octave (or two) off the singer's range move into it, when the octave fits. Returns how many."""
    if not rng:
        return 0
    lo, hi = rng
    moved = 0
    for x in notes:
        m = int(round(float(x.get("midi") or 0)))
        if not m or lo <= m <= hi:
            continue
        for shift in (12, -12, 24, -24):
            if lo <= m + shift <= hi:
                x["midi"] = m + shift
                moved += 1
                break
    return moved
