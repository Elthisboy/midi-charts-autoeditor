"""
Which LRCLIB lyrics belong to a song whose names come from a video title.

    split_credit(title)                   «Song (By: X)» → (Song, X, sure)
    find(song, http, lengths, manual)     → {plain, synced, artist, title, note} or {note} when there is none it can trust

Wrong lyrics are worse than none: a hit counts only when its title is the same, it is not another version
(cover, live, another language…), its length fits and something ties it to the song — the artist, the credit
in brackets, the channel, or the album (the film a video names instead of the singer). Anything else is only
mentioned in the note, for the user to decide.
"""
from __future__ import annotations

import json
import re
import time
import unicodedata
import urllib.error
import urllib.parse
from difflib import SequenceMatcher

API = "https://lrclib.net/api/"
NEAR, STRICT_NEAR = 5.0, 12.0          # seconds: loose searches / the song's own artist and title

# «(By: X)», «(interpretada por X)» can only be a credit; «(by X)», «(por X)», «(de X)» may be part of the name
_CREDIT = re.compile(
    r"\s*[\(\[\{]\s*(?:(?P<sure>(?:by|por|artista?|int[ée]rprete|singer)\s*:|(?:interpretad[oa]|cantad[oa])\s+por\b\s*:?|"
    r"(?:performed|sung)\s+by\b\s*:?)|(?P<maybe>(?:by|por|de)\b\s*:?))\s*(?P<who>[^\)\]\}]+?)\s*[\)\]\}]", re.I)
_BRACKETS = re.compile(r"\s*[\(\[\{][^\)\]\}]*[\)\]\}]")
_VERSIONS = {
    "live": r"live|en vivo|en directo|unplugged", "cover": r"covers?|tribut[eo]|originally|in the style of", "karaoke": r"karaoke|instrumental",
    "remix": r"remix|mix|mashup", "speed": r"slowed|sped up|nightcore|8d", "acoustic": r"acoustic|ac[uú]stic[oa]",
    "reprise": r"reprise|repris", "demo": r"demo",
    "es": r"spanish|espa[nñ]ol|castellano|latino", "en": r"english|ingl[eé]s", "other": r"italian[oa]?|french|fran[cç]ais|portugu[eê]s|german|deutsch|japanese",
}


def norm(text: str) -> str:
    t = unicodedata.normalize("NFKD", text or "")
    t = "".join(c for c in t if not unicodedata.combining(c)).lower()
    t = re.sub(r"['’`´]", "", t).replace("&", " and ")
    return re.sub(r"[\W_]+", " ", t).strip()


def split_credit(title: str) -> tuple[str, str, bool]:
    m = _CREDIT.search(title or "")
    if not m:
        return title, "", False
    rest = re.sub(r"\s{2,}", " ", title[:m.start()] + " " + title[m.end():]).strip(" -–—")
    if not rest:
        return title, "", False
    return rest, m.group("who").strip(" \"'“”«»"), bool(m.group("sure"))


def base(title: str) -> str:
    """The bare name: no brackets (unless it is all there is)."""
    return norm(_BRACKETS.sub("", title or "")) or norm(title)


def versions(title: str) -> set[str]:
    """What the title says it is: only in brackets or after a dash, so that «Live Forever» is no live version."""
    extra = " ".join(re.findall(r"[\(\[\{]([^\)\]\}]*)", title or "") + re.split(r"\s[-–—|]\s", title or "")[1:])
    return {k for k, rx in _VERSIONS.items() if re.search(rf"\b(?:{rx})\b", extra, re.I)}


def language(text: str) -> str:
    words = norm(text).split()
    es = sum(w in ("que", "de", "la", "el", "no", "y", "en", "mi", "un", "una", "con", "por", "los", "es", "se", "te", "yo") for w in words)
    en = sum(w in ("the", "you", "i", "and", "to", "my", "of", "in", "it", "is", "that", "your", "im", "for", "we", "on") for w in words)
    return "es" if es > 2 * en else "en" if en > 2 * es else ""


def same_version(want: str, got: str, lyrics: str = "") -> bool:
    a, b = versions(want), versions(got)
    # «Ben 10 (Latino)»: a hit that does not say so will do if its words are in that language
    return a == b or (b < a and a - b == {language(lyrics)})


def same_title(want: str, got: str, lyrics: str = "") -> bool:
    if not same_version(want, got, lyrics):
        return False
    a, forms = base(want), {base(got), base(re.split(r"\s[-–—]\s", got or "")[0])}
    if not a:
        return False
    for b in forms:
        if a == b:
            return True
        if (re.findall(r"\d+", a) == re.findall(r"\d+", b) and min(len(a), len(b)) >= 8
                and SequenceMatcher(None, a, b, autojunk=False).ratio() >= 0.92):
            return True
    return False


def same_artist(a: str, b: str) -> bool:
    x, y = norm(a), norm(b)
    if not x or not y:
        return False
    if f" {x} " in f" {y} " or f" {y} " in f" {x} ":
        return True
    x, y = base(a).replace(" ", ""), base(b).replace(" ", "")      # «Lazy Town (Robbie Rotten)» = «LazyTown»
    return x == y or (min(len(x), len(y)) >= 6 and SequenceMatcher(None, x, y, autojunk=False).ratio() >= 0.88)


def song_lengths(audio) -> list[float]:
    """
    The lengths the song may have inside the audio: all of it, and without what a video puts before or after a
    silence (a logo, credits, another clip). A length only counts later if LRCLIB has the song with it.
    """
    import numpy as np
    import soundfile as sf
    levels = []
    with sf.SoundFile(str(audio)) as f:
        n = f.samplerate // 10
        for block in f.blocks(n * 100, dtype="float32", always_2d=True):
            m = block.mean(axis=1)
            m = m[: len(m) // n * n].reshape(-1, n)
            levels.append(np.sqrt((m ** 2).mean(axis=1)))
        total = f.frames / f.samplerate
    rms = np.concatenate(levels) if levels else np.zeros(0)
    if not len(rms) or rms.max() <= 0:
        return [total]
    quiet = rms < np.median(rms) * 10 ** (-32 / 20)
    gaps, start = [], None
    for i, q in enumerate([*quiet, False]):
        if q and start is None:
            start = i
        elif not q and start is not None:
            if i - start >= 10:
                gaps.append((start / 10, i / 10))
            start = None
    starts = [0.0] + [b for _, b in gaps]
    ends = [b for _, b in gaps] + [total]            # the fade-out and its silence belong to the song
    out = [total]
    for s in starts:
        for e in ends:
            if e - s >= max(60.0, 0.6 * total) and all(abs(e - s - x) > 1 for x in out):
                out.append(round(e - s, 1))
    return out


def _span(s: float) -> str:
    return f"{int(s) // 60}:{int(s) % 60:02d}"


class _Client:
    def __init__(self, http):
        self.http, self.failed, self.seen = http, False, {}

    def __call__(self, path: str, **q):
        url = API + path + "?" + urllib.parse.urlencode({k: v for k, v in q.items() if v})
        if url in self.seen:
            return self.seen[url]
        data = None
        for wait in (0, 1, 3):                       # it is a small free service: now and then it is busy
            time.sleep(wait)
            try:
                data = json.loads(self.http(url))
                break
            except urllib.error.HTTPError as e:
                if e.code in (400, 404):             # it does not have the song
                    break
            except Exception:  # noqa: BLE001  (no connection, time out)
                pass
        else:
            self.failed = True
        self.seen[url] = data
        return data


def _usable(h) -> bool:
    return bool(h and h.get("plainLyrics") and not h.get("instrumental"))


def find(song: dict, http, lengths: list[float] | None = None, manual: bool = False) -> dict:
    """
    `song`: title, artist, album, duration and, when known, alt_artists (channel, credits). `lengths`: song_lengths.
    `manual`: the user is searching and will read the result, so the best doubtful hit comes too, with its note.
    """
    api = _Client(http)
    artist, title, album = song.get("artist") or "", song.get("title") or "", song.get("album") or ""
    total = float(song.get("duration") or 0)
    lengths = [x for x in ([total] if total else []) + list(lengths or []) if x > 0]
    bare, credit, _ = split_credit(title)
    others = [a for a in [credit, *(song.get("alt_artists") or [])] if a and a.strip()]
    known = [a for a in [artist, *others] if a]
    doubtful: list[dict] = []

    def gap(h, first_only=False) -> float:
        d = float(h.get("duration") or 0)
        return min((abs(d - x) for x in (lengths[:1] if first_only else lengths)), default=0.0)

    def result(h, new_artist, new_title) -> dict:
        d, note = float(h.get("duration") or 0), ""
        if total and total - d > STRICT_NEAR:
            note = f"el vídeo dura {_span(total)} y la canción {_span(d)}: lo que sobra queda sin letra"
        return {"plain": h["plainLyrics"], "synced": h.get("syncedLyrics") or "", "artist": new_artist, "title": new_title, "note": note}

    def choose(hits, want_title, artists, near):
        ok = []
        for h in hits or []:
            if not _usable(h) or not same_title(want_title, h.get("trackName") or "", h["plainLyrics"]):
                continue
            by = next((a for a in artists if same_artist(a, h.get("artistName") or "")), None)
            if by is None and not any(norm(a) == norm(h.get("albumName") or "") and norm(a) != norm(want_title) for a in artists):
                doubtful.append(h)
            elif gap(h) > near:
                doubtful.append(h)
            else:
                ok.append((int(gap(h) / 3), not h.get("syncedLyrics"), gap(h), len(ok), h, by))
        return min(ok)[4:] if ok else None

    # 1. the names as they are, and the other way round («Canción - Artista»)
    for a, t, al in ((artist, title, album), (title, artist, "")):
        if not a or not t:
            continue
        h = api("get", artist_name=a, track_name=t, album_name=al, duration=str(round(total)) if total else "")
        if _usable(h) and same_version(t, h.get("trackName") or "", h["plainLyrics"]):
            return result(h, a, t)
        got = choose(api("search", track_name=t, artist_name=a), t, [a], STRICT_NEAR)
        if got:
            return result(got[0], a, t)

    # 2. who else may sing it, then the title alone, then a free search
    titles = list(dict.fromkeys(x for x in (bare, _BRACKETS.sub("", bare).strip(),
                                            re.sub(r"\s+con\s+\S.*$", "", bare, flags=re.I)) if len(norm(x)) > 1))
    searches = [(t, {"track_name": t, "artist_name": a}) for a in dict.fromkeys([*others[:4], artist]) if a for t in titles]
    searches += [(t, {"track_name": t}) for t in titles]
    searches += [(titles[0], {"q": f"{norm(titles[0])} {norm(a)}".strip()}) for a in dict.fromkeys([*others[:2], artist]) if a and titles]
    if credit and artist and artist != credit:       # «Canción - Película (By: X)»: the name is in the artist's place
        searches.append((artist, {"track_name": artist, "artist_name": credit}))
    for t, q in searches:
        # versions are judged on the whole title: «Chiquitita (Spanish Version)» is not «Chiquitita»
        want = t if versions(t) == versions(bare) or t == artist else bare
        got = choose(api("search", **q), want, known, NEAR)
        if got:
            h, by = got
            return result(h, by if by and by != artist else artist, t if by and by != artist else title)

    # 3. nothing to trust: say what there is
    if api.failed:
        return {"note": "LRCLIB no responde: prueba otra vez en un rato"}
    if not doubtful:
        return {"note": ""}
    h = min(doubtful, key=lambda x: (not any(same_artist(a, x.get("artistName") or "") for a in known), gap(x), not x.get("syncedLyrics")))
    note = f"LRCLIB tiene «{h.get('artistName')} — {h.get('trackName')}» ({_span(float(h.get('duration') or 0))}), pero no es seguro que sea esta"
    return {**result(h, artist, title), "note": note, "doubtful": True} if manual else {"note": note}
