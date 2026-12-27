"""
Trains tools/vocalai/models/duet_who.json: who sings a syllable of a man + woman duet (man / woman / both).

    python duet_who.py prepare      separation, stems, pitch and features of the songs (library, read only)
    python duet_who.py cross        leave-one-song-out accuracy
    python duet_who.py train        the final model: the training and design songs, never the check ones

The truth are the official HARM1 / HARM2 tracks; which one is the man is taken from the stems, per song.
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import time
from pathlib import Path

import numpy as np

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / "bench"), str(ROOT / "vocalai")]
import common as C      # noqa: E402
import duet             # noqa: E402
import duets as D       # noqa: E402

MODEL_DIR = Path(os.environ["DUET_MODEL_DIR"]) if os.environ.get("DUET_MODEL_DIR") else None
EXTRA = [
    "John Travolta - Olivia Newton-John - Summer Nights",
    "Shakira - La Bicicleta (ft Carlos Vives)",
    "Selena Goméz - Baila Conmigo",
    "Stevie Nicks - Stop Draggin' My Heart Around",
    "Gotye - Somebody That I Used to Know",
    "Animotion - Obsession",
    "Mon Laferte - Mi Buen Amor (ft. Bunbury)",
    "Esteman - Te Alejas Màs De Mì (con Daniela Spalla)",
    "Camilo, Evaluna Montaner - Índigo",
    "Demi Lovato (ft Joe Jonas) - This is Me",
    "Demi Lovato - On the Line (Feat. Jonas Brothers)",
    "Meaghan Martin & Matthew 'Mdot' Finley - Tear It Down",
    "Dua Lipa - Lost in Your Light (feat. Miguel)",
    "Pimpinela - A Esa",
    "The Human League - Don't You Want Me",
]


def songs():
    return [(n, "train") for n in EXTRA] + D.songs()


def prepare():
    import vocalai as va
    device = va.pick_device("auto")
    for i, (name, role) in enumerate(songs(), 1):
        d = D.ddir(name) / "work"
        out = d / "who.npz"
        if out.exists():
            continue
        t0 = time.time()
        d.mkdir(parents=True, exist_ok=True)
        voc, m, f = d / "vocals.wav", d / "male.wav", d / "female.wav"
        va.cmd_separate(argparse.Namespace(inp=str(C.mix_audio(name, d.parent / "mix.wav")), out=str(voc), model="htdemucs_ft", device=device))
        if not (m.exists() and f.exists()):
            duet.split_voices(voc, m, f, MODEL_DIR or va.AI_ROOT / "uvr")
        for s in ("male", "female"):
            va.cmd_pitch(argparse.Namespace(inp=str(d / f"{s}.wav"), out=str(d / f"f0_{s}.json"), model="full", device=device))
        tr = D.official(name)
        syl = D.union(tr["HARM1"], tr["HARM2"])
        spans = [(s / 1000, e / 1000) for s, e, _ in syl]
        y = duet.load16(voc)
        h = duet.Heard(y, duet.load16(m), duet.load16(f), va.read_json(d / "f0_male.json"), va.read_json(d / "f0_female.json"),
                       lambda segs: va._singer_embeddings(y, 16000, segs, device)[0])
        X = np.array([h.describe(s, e) for s, e in spans])
        who = np.array([3 if len(w) == 2 else next(iter(w)) for _, _, w in syl])
        np.savez(d / "prints.npz", **{f"{k}{i}": v for i, (c, z) in enumerate(h.prints) for k, v in (("c", c), ("z", z))})
        np.savez(out, X=X, spans=np.array(spans), who=who, enrolled=h.enrolled, similarity=h.similarity)
        va.write_json(d / "pair.json", {"role": role, "name": name, **h.stats()})
        print(f"[{i}] {role} {name}: {time.time() - t0:.0f} s, huellas {h.enrolled}, parecido {h.similarity:.2f}", flush=True)



# not a man and a woman: one singer (with their own backing voices), two men, two women
OTHERS = {
    "tune": ["Eagles Of Death Metal - Cherry Cola", "Fother Muckers - 2022", "Soundgarden - Black Hole Sun", "Garbage - I Think I'm Paranoid",
             "Filter - Take A Picture", "Blondie - Heart of Glass", "Adele - Rolling in the Deep", "HA-ASH - Lo Aprendi De Ti (Primera Fila - En Vivo)",
             "Aventura - Ella y Yo (ft. Don Omar)", "Michael Jackson - Rock With You", "Queen - Under Pressure (RB3 version)", "Olivia Rodrigo - Deja Vu"],
    "check": ["Nine Inch Nails - The Hand That Feeds", "Incubus - Adolescents", "The Runaways - Cherry Bomb", "Scorpions - Wind of Change",
              "La Sonora De Tommy Rey - Un Año Más", "Oliver Tree - Hurt", "The Offspring - Hammerhead", "Morat - Punto Y Aparte (con Pablo López)",
              "Bruno Mars - Grenade", "Dua Lipa - New Rules", "HA-ASH - Ex de Verdad", "Miley Cyrus - Flowers"],
}


def others():
    """How the songs that are not a man + woman duet look to Heard.is_pair()."""
    import vocalai as va
    device = va.pick_device("auto")
    for role, names in OTHERS.items():
        for name in names:
            d = C.WORK / "duets_others" / C.song_dir(name).name / "work"
            d.mkdir(parents=True, exist_ok=True)
            va.cmd_separate(argparse.Namespace(inp=str(C.mix_audio(name, d.parent / "mix.wav")), out=str(d / "vocals.wav"), model="htdemucs_ft", device=device))
            pair_stats(role, name, d, va, device)


def pair_stats(role, name, d, va, device):
    if (d / "pair.json").exists():
        return
    m, f = d / "male.wav", d / "female.wav"
    if not (m.exists() and f.exists()):
        duet.split_voices(d / "vocals.wav", m, f, MODEL_DIR or va.AI_ROOT / "uvr")
    for s in ("male", "female"):
        va.cmd_pitch(argparse.Namespace(inp=str(d / f"{s}.wav"), out=str(d / f"f0_{s}.json"), model="full", device=device))
    h = duet.Heard(duet.load16(d / "vocals.wav"), duet.load16(m), duet.load16(f), va.read_json(d / "f0_male.json"), va.read_json(d / "f0_female.json"),
                   lambda segs: va._singer_embeddings(None, 16000, segs, device)[0])
    st = {"role": role, "name": name, **h.stats()}
    va.write_json(d / "pair.json", st)
    print(json.dumps(st, ensure_ascii=False), flush=True)


def line_of(name, spans) -> np.ndarray:
    """The lyric line (phrase of PART VOCALS) of each syllable."""
    import vocals as V
    starts = np.array([s for s, _ in V.read_official(C.LIB / name / "notes.mid")[1]]) / 1000
    return np.searchsorted(starts, spans[:, 0] + 0.03)


def load(roles):
    """[(name, X with context, who (0 man, 1 woman, 2 both), spans, line)]"""
    out = []
    for name, role in songs():
        f = D.ddir(name) / "work" / "who.npz"
        if role not in roles or not f.exists():
            continue
        z = np.load(f)
        X, who, spans = z["X"], z["who"], z["spans"]
        d = X[:, 3]                                                 # man − woman level
        flip = np.median(d[who == 1]) < np.median(d[who == 2])      # HARM1 is the woman
        y = np.where(who == 3, 2, np.where((who == 1) != flip, 0, 1))
        out.append((name, duet.add_context(X, spans), y, spans, line_of(name, spans)))
    return out


def fit(data, C_=0.03):
    from sklearn.linear_model import LogisticRegression
    X = np.concatenate([x for _, x, *_ in data])
    y = np.concatenate([t for _, _, t, *_ in data])
    w = np.concatenate([np.full(len(t), 1.0 / len(t)) for _, _, t, *_ in data])      # every song counts the same
    w *= len(y) / len(data)
    mean, std = X.mean(0), X.std(0) + 1e-6
    m = LogisticRegression(C=C_, max_iter=3000).fit(np.clip((X - mean) / std, -5, 5), y, sample_weight=w)
    # how often the singer changes from a syllable to the next, by the silence between them
    T = np.ones((2 * (len(duet.GAPS) + 1), 3, 3))
    for _, _, t, sp, ln in data:
        for i in range(1, len(t)):
            T[duet.gap_class(sp[i][0] - sp[i - 1][1], ln[i] != ln[i - 1]), t[i - 1], t[i]] += 1
    T /= T.sum(2, keepdims=True)
    prior = np.bincount(y, weights=w, minlength=3) / w.sum()
    return {"mean": mean.tolist(), "std": std.tolist(), "coef": m.coef_.tolist(), "bias": m.intercept_.tolist(),
            "trans": np.log(T).tolist(), "prior": np.log(prior).tolist()}


def heard_so(X, y):
    """
    False where the stems say the opposite of the chart: a lane is not always one singer (they swap, or a lane
    takes the backing voices), and in many charts both lanes carry what only one sings.
    """
    dm, df = X[:, 0] * 10, X[:, 1] * 10
    return ~((y == 2) & (np.minimum(dm, df) < -20) | (y == 0) & (dm < df - 12) | (y == 1) & (df < dm - 12))


def clean(data, rounds=2, C_=0.03, floor=0.1, ok=None):
    """
    The songs without the syllables the audio contradicts, nor the ones that a model trained on the other songs finds
    very unlikely. Measured on all the syllables as charted, leave one song out, design songs: 0.78 → 0.80.
    """
    good = [(ok or heard_so)(X, y) for _, X, y, *_ in data]
    keep = list(good)
    pick = lambda skip=None: [(n, X[k], y[k], sp[k], ln[k]) for i, ((n, X, y, sp, ln), k) in enumerate(zip(data, keep)) if i != skip and k.mean() > 0.5]
    for _ in range(rounds):
        L = [duet.log_posteriors(fit(pick(i), C_), data[i][1]) for i in range(len(data))]
        keep = [g & (np.exp(l[np.arange(len(y)), y]) >= floor) for g, l, (_, _, y, *_) in zip(good, L, data)]
    return pick()


def second(data, C_=0.01):
    """The classifier that also hears whose voice-print each syllable has: {first, second}."""
    first = fit(clean(data))
    more = []
    for i, (n, X, y, sp, ln) in enumerate(data):
        # the first answer as it is in a new song: from a model that did not see this one
        m = fit(clean(data[:i] + data[i + 1:]))
        p = duet.decode(m, duet.log_posteriors(m, X), sp, ln)
        more.append((n, np.concatenate([X, duet.likeness(prints(n), p, sp)], axis=1), y, sp, ln))
    ok = lambda X, y: ~((y == 2) & (np.minimum(X[:, 0], X[:, 1]) < -2) & (np.abs(X[:, -1]) > 0.25)
                        | (y == 0) & (X[:, 0] < X[:, 1] - 1.2) & (X[:, -1] < 0) | (y == 1) & (X[:, 1] < X[:, 0] - 1.2) & (X[:, -1] > 0))
    return {"first": first, "second": fit(clean(more, 1, C_, ok=ok), C_)}


def prints(name) -> list:
    with np.load(D.ddir(name) / "work" / "prints.npz") as z:
        return [(z[f"c{i}"], z[f"z{i}"]) for i in range(len(duet.PRINT_WINS))]


def answer(m, name, X, sp, ln):
    """who_sings, syllable by syllable."""
    S = duet.log_posteriors(m["first"], X)
    for _ in range(2):
        like = duet.likeness(prints(name), duet.decode(m["first"], S, sp, ln), sp)
        S = duet.log_posteriors(m["second"], np.concatenate([X, like], axis=1))
    return duet.one_voice(duet.decode(m["second"], S, sp, ln), S, X, like, sp, ln)


def cross():
    """Leave one song out, on the design songs (all their syllables, as charted)."""
    data, names, tot = load(("train", "design")), [n for n, _ in D.songs("design")], []
    for k, (name, X, y, sp, ln) in enumerate(data):
        if name not in names:
            continue
        p = answer(second(data[:k] + data[k + 1:]), name, X, sp, ln)
        r = [np.mean(p == y)] + [np.mean(p[y == c] == c) if (y == c).any() else np.nan for c in range(3)]
        tot.append(r)
        print(f"{name[:44]:44} {len(y):4}  todo {r[0]:.2f}   hombre {r[1]:.2f} mujer {r[2]:.2f} dos {r[3]:.2f}", flush=True)
    print("== " + " ".join(f"{v:.3f}" for v in np.nanmean(tot, 0)))


def train():
    data = load(("train", "design"))
    m = second(data)
    m["songs"] = len(data)
    duet.WHO_MODEL.write_text(json.dumps(m), encoding="utf-8")
    print(f"{len(data)} canciones, {sum(len(y) for _, _, y, *_ in data)} sílabas → {duet.WHO_MODEL}")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    {"prepare": prepare, "others": others, "cross": cross, "train": train}[sys.argv[1]]()
