"""
A song from a link: YouTube / YouTube Music videos and playlists, Spotify tracks, albums and playlists.

    resolve(url)                       → [{title, artist, album, duration, url | query, thumbnail, source}]
    mark_duets(songs)                  adds {duet, singers}: do two different artists sing it?
    fetch(song, out_dir, progress)     → out_dir/song.ogg, album.jpg, lyrics.txt (+ lyrics.lrc), info.json

Spotify does not hand out its audio (it is encrypted): from its links only the names and durations are
read (the public embed page, no account needed) and the audio is looked up on YouTube. The lyrics come
from LRCLIB (lrclib.net: free, no key), with the line times when it has them (which ones: lyrics_lookup.py).

Needs yt-dlp and imageio-ffmpeg in the AI environment (the editor installs them the first time).
"""
from __future__ import annotations

import json
import re
import shutil
import unicodedata
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import lyrics_lookup

UA = "MidiLyricEditor (https://lrclib.net client)"

# words a video title adds to the song's name
_NOISE = re.compile(
    r"\s*[\(\[\{][^\)\]\}]*\b(official|oficial|video|vídeo|audio|lyrics?|letra|visualizer|visualiser|hd|hq|4k|"
    r"remaster(ed)?|mv|clip|en vivo|live)\b[^\)\]\}]*[\)\]\}]",
    re.I)
# «con» only in brackets: «Sueño con Serpientes» is a name
_FEAT = re.compile(r"\s*[\(\[]?\s*\b(feat\.?|ft\.?|featuring)\s+[^\)\]]*[\)\]]?|\s*[\(\[]\s*con\s+[^\)\]]*[\)\]]", re.I)


# what a video says about itself, never the name of the song: «Letra», «Video Oficial», «Official Lyric Video HD»…
_ABOUT = (r"(?:official|oficial|music|musical|video ?clip|videoclip|video|vídeo|audio|lyrics?|letras?|con|with|completa|visuali[sz]er|"
          r"hd|hq|4k|1080p|720p|full|mv|m/v|clip|song|canci[oó]n|subtitulad[oa]|sub|español|en|y)")
_ONLY_ABOUT = re.compile(rf"^(?:{_ABOUT}[\s:.,&+]*)+$", re.I)
# words that say nothing by themselves («Con», «Song», «Español»): a piece made only of them stays
_REALLY_ABOUT = re.compile(r"\b(official|oficial|video|vídeo|video ?clip|audio|lyrics?|letras?|visuali[sz]er|hd|hq|4k|1080p|720p|mv|m/v|clip)\b", re.I)
# the same without brackets or bars, at the end: «Song Official Video», «Canción con letra», «Song Lyrics HD»
_TAIL = re.compile(r"\s+(?:(?:official|oficial)\s+(?:(?:music|lyrics?|hd|4k)\s+)*(?:video|vídeo|audio|clip|visuali[sz]er|mv)|(?:video|vídeo|audio|videoclip)\s+oficial|"
                   r"(?:music|lyrics?)\s+video|(?:con|with|\+|y)\s+(?:la\s+)?(?:letra|lyrics)|letra\s+completa|hd|hq|4k|1080p)\s*$", re.I)
_LONE_TAIL = re.compile(r"^(\S+\s+\S.*?)\s+(?:letra|lyrics?|visuali[sz]er)\s*$", re.I)
_ORNAMENT = re.compile("[\u2190-\u21ff\u2300-\u23ff\u2500-\u27bf\u2900-\u297f\u2b00-\u2bff\u3010\u3011\ufe0f\u200b-\u200f\U0001f000-\U0001faff]+")
_QUOTED = re.compile(r"^[\"“”«»„]+(.+?)[\"“”«»„]+$")


def _about(piece: str) -> bool:
    piece = piece.strip(" -–—[](){}")
    return not piece or bool(_ONLY_ABOUT.match(piece) and _REALLY_ABOUT.search(piece))


def clean_title(t: str) -> str:
    """The name alone: «Mi Canción // Letra», «♪ Song (Official Video) HD | Channel» → «Mi Canción», «Song»."""
    whole = re.sub(r"\s{2,}", " ", t or "").strip()
    t = _NOISE.sub("", whole)
    t = re.sub(r"(?:^|\s)#\w+", "", _ORNAMENT.sub(" ", t))
    t = re.sub(r"\s*[|｜¦]+\s*.*$", "", t) if not _about(re.split(r"[|｜¦]", t)[0]) else re.sub(r"^[^|｜¦]*[|｜¦]+\s*", "", t)   # «Song | Channel extras»
    pieces = [x.strip() for x in re.split(r"\s*(?:/{2,}|\\+|[•·~]{1,}(?=\s))\s*", t)]
    pieces = [x for x in pieces if not _about(x)]
    if len(pieces) > 1:                                     # «Artist // Song»; «Artist - Song // Film»
        pieces = pieces[:1] if re.search(r"\s[-–—]\s", pieces[0]) else [" - ".join(pieces[:2])]
    t = pieces[0] if pieces else ""
    for sep, join in ((r"\s+[-–—]\s+", " - "), (r"\s+/\s+", " / "), (r"\s*:\s+", ": ")):
        parts = re.split(sep, t)
        if len(parts) > 1 and any(_about(x) for x in parts):
            t = join.join(x for x in parts if not _about(x))
    while (m := _TAIL.search(t)) and m.start() > 0:
        t = t[:m.start()]
    head, dash, name = t.rpartition(" - ")
    t = head + dash + _LONE_TAIL.sub(r"\1", name)         # «Mala Letra» is a name, «Mi Canción Letra» is not
    t = re.sub(r"[\(\[\{]\s*[\)\]\}]", "", t)
    t = re.sub(r"\s{2,}", " ", t).strip(" -–—/\\|_*,;")
    t = _QUOTED.sub(r"\1", t).strip()
    return t or whole


def split_artist_title(text: str, uploader: str = "") -> tuple[str, str]:
    """«Artist - Title (Official Video)» → (Artist, Title); otherwise the uploader («X - Topic» → X)."""
    t = clean_title(text)
    m = re.match(r"^(.+?)\s+[-–—]\s+(.+)$", t)
    if m:
        return _QUOTED.sub(r"\1", m.group(1).strip()), _QUOTED.sub(r"\1", m.group(2).strip())
    up = re.sub(r"\s*-\s*Topic$", "", uploader or "").strip()
    up = re.sub(r"(VEVO|Official)$", "", up, flags=re.I).strip()
    return up, t


def all_artists(song: dict) -> str:
    """«Artist, Guest» when the song is known to be of several: the name of the song in the game says them all."""
    who, artist = song.get("singers") or "", song.get("artist") or ""
    if not song.get("duet") or song.get("edited") or _plain(artist) == _plain(who) or not _plain(artist) or _plain(artist) not in _plain(who):
        return artist
    names = list(dict.fromkeys(x.strip() for x in who.split(",") if x.strip()))
    return ", ".join(names)


# ── is it yt-dlp that has fallen behind? ──────────────────────────────────────

class OutdatedDownloader(RuntimeError):
    """YouTube changed and this yt-dlp no longer gets through: worth updating it and trying again."""


# the video itself or the connection: a newer yt-dlp changes nothing
_NOT_THE_TOOL = re.compile(
    r"private video|video unavailable|video is unavailable|no longer available|has been removed|been terminated|"
    r"copyright|in your country|who has blocked|confirm your age|age.restricted|members.only|join this channel|"
    r"requires payment|premieres in|live event will begin|unsupported url|not a valid url|incomplete youtube id|"
    r"getaddrinfo|name resolution|timed out|connection (?:refused|reset|aborted)|network is unreachable|"
    r"certificate|too many requests|error 429|no space left|permission denied|winerror", re.I)
_THE_TOOL = re.compile(
    r"error 40[03]\b|requested format is not available|only images are available|(?:unable|failed) to extract|"
    r"nsig|signature|challenge|not a bot|po.token|player response|page needs to be reloaded|file is empty|"
    r"latest version|yt-dlp -U", re.I)


def looks_outdated(error) -> bool:
    text = str(error)
    return bool(_THE_TOOL.search(text)) and not _NOT_THE_TOOL.search(text)


def _ydl(extra: dict | None = None):
    import yt_dlp
    opts = {"quiet": True, "no_warnings": True, "noprogress": True, "extract_flat": "in_playlist", "skip_download": True}
    # YouTube wants its JavaScript challenge solved: deno (yt-dlp's default) or Node.js when installed
    runtimes = {"deno": {}}
    if shutil.which("node"):
        runtimes["node"] = {}
    opts["js_runtimes"] = runtimes
    opts.update(extra or {})
    return yt_dlp.YoutubeDL(opts)


def _song_from_entry(e: dict) -> dict:
    url = e.get("webpage_url") or e.get("url") or ""
    if url and not url.startswith("http"):
        url = f"https://www.youtube.com/watch?v={url}"
    if e.get("id") and "youtube" not in url and "youtu.be" not in url:
        url = f"https://www.youtube.com/watch?v={e['id']}"
    artist = e.get("artist") or (e.get("artists") or [None])[0] or ""
    title = e.get("track") or ""
    if not (artist and title):
        a, t = split_artist_title(e.get("title") or "", e.get("channel") or e.get("uploader") or "")
        artist, title = artist or a, title or t
    # «Film - Song (By: X)» is X's song; whoever else is named (film, channel, other artists) helps to find the lyrics
    bare, credit, sure = lyrics_lookup.split_credit(title)
    named = [artist]
    if credit and sure:
        artist, title = credit, bare
    channel = re.sub(r"\s*-\s*Topic$|\s*(VEVO|Official|Oficial)$", "", e.get("channel") or e.get("uploader") or "", flags=re.I).strip()
    named += [a for a in e.get("artists") or [] if a] + [channel]
    thumbs = e.get("thumbnails") or []
    return {"title": clean_title(_FEAT.sub("", title)), "artist": artist.split(",")[0].strip(), "album": e.get("album") or "",
            "alt_artists": list(dict.fromkeys(a for a in named if a and a != artist)),
            "duration": float(e.get("duration") or 0), "url": url, "query": "",
            "thumbnail": e.get("thumbnail") or (thumbs[-1]["url"] if thumbs else ""), "source": "youtube",
            "_title": e.get("title") or title, "_artists": e.get("artists") or [artist]}


# ── Spotify (names only) ──────────────────────────────────────────────────────

def _http(url: str, timeout: float = 20.0) -> bytes:
    req = urllib.request.Request(url, headers={"User-Agent": UA, "Accept-Language": "es,en;q=0.8"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return r.read()


def _find(obj, key):
    """The first value of `key` anywhere in a JSON tree."""
    if isinstance(obj, dict):
        if key in obj:
            return obj[key]
        for v in obj.values():
            r = _find(v, key)
            if r is not None:
                return r
    elif isinstance(obj, list):
        for v in obj:
            r = _find(v, key)
            if r is not None:
                return r
    return None


def spotify(url: str) -> list[dict]:
    m = re.search(r"open\.spotify\.com/(?:intl-[a-z]+/)?(track|album|playlist)/([A-Za-z0-9]+)", url)
    if not m:
        raise ValueError("No es un enlace de Spotify de canción, álbum o lista")
    kind, sid = m.groups()
    html = _http(f"https://open.spotify.com/embed/{kind}/{sid}").decode("utf-8", "replace")
    j = re.search(r'<script id="__NEXT_DATA__" type="application/json">(.*?)</script>', html, re.S)
    if not j:
        raise ValueError("Spotify no devolvió los datos de la página")
    data = json.loads(j.group(1))
    entity = _find(data, "entity") or {}
    out = []
    tracks = entity.get("trackList") or []
    if kind == "track" or not tracks:
        artists = ", ".join(a.get("name", "") for a in entity.get("artists") or [])
        out.append({"title": entity.get("name") or entity.get("title") or "", "artist": artists.split(",")[0].strip(),
                    "album": "", "duration": (entity.get("duration") or 0) / 1000.0,
                    "_credited": [a.get("name", "") for a in entity.get("artists") or []]})
    else:
        for t in tracks:
            out.append({"title": t.get("title") or "", "artist": (t.get("subtitle") or "").split(",")[0].strip(),
                        "album": entity.get("name", "") if kind == "album" else "", "duration": (t.get("duration") or 0) / 1000.0,
                        "_credited": spotify_artists(t.get("subtitle") or "")})
    cover = ""
    imgs = _find(entity, "sources") or []
    if imgs:
        cover = max(imgs, key=lambda i: i.get("width") or 0).get("url", "")
    for s in out:
        s.update({"_title": s["title"], "title": clean_title(_FEAT.sub("", s["title"])), "url": "", "thumbnail": cover if kind != "playlist" else "",
                  "source": "spotify", "query": f"{s['artist']} - {s['title']}"})
    return [s for s in out if s["title"]]


def _blocked_info(url: str) -> dict:
    """The names of a video YouTube will not play here (blocked by its rights holder, region…): the music
    client still tells its title and length, and the song is then looked up in another upload."""
    with _ydl({"extractor_args": {"youtube": {"player_client": ["web_music"]}}, "ignore_no_formats_error": True}) as y:
        info = y.extract_info(url, download=False)
    s = _song_from_entry(info)
    s.update({"url": "", "query": f"{s['artist']} - {s['title']}", "blocked": info.get("id", "")})
    return s


def resolve(url: str, last_try: bool = True) -> list[dict]:
    """The songs of a link. Not the last try: an outdated yt-dlp is told apart instead of worked around."""
    url = url.strip()
    if "spotify.com" in url:
        return spotify(url)
    try:
        with _ydl() as y:
            info = y.extract_info(url, download=False)
    except Exception as e:  # noqa: BLE001
        if not last_try and looks_outdated(e):
            raise OutdatedDownloader(str(e)) from None
        if "list=" in url or "playlist" in url:
            raise
        try:
            return [_blocked_info(url)]
        except Exception:  # noqa: BLE001
            raise e from None
    entries = info.get("entries") if info.get("_type") in ("playlist", "multi_video") else None
    if entries is not None:
        return [_song_from_entry(e) for e in entries if e and (e.get("id") or e.get("url"))]
    return [_song_from_entry(info)]


def find_on_youtube(artist: str, title: str, duration: float, exclude: str = "") -> dict | None:
    """The best YouTube upload of a song named elsewhere: close in length, not a live / cover / karaoke."""
    with _ydl() as y:
        res = y.extract_info(f"ytsearch8:{artist} - {title} audio", download=False)
    best, best_score = None, -1e9
    want = f"{artist} {title}".lower()
    for e in res.get("entries") or []:
        if exclude and e.get("id") == exclude:
            continue
        name = (e.get("title") or "").lower()
        up = (e.get("channel") or e.get("uploader") or "").lower()
        d = float(e.get("duration") or 0)
        score = 0.0
        if duration and d:
            score -= min(60.0, abs(d - duration)) * 2
        score += sum(3 for w in re.findall(r"\w+", title.lower()) if w in name)
        score += 4 if artist.lower() in name or artist.lower() in up else 0
        score += 6 if up.endswith(" - topic") else 0
        for bad in ("live", "en vivo", "cover", "karaoke", "remix", "instrumental", "8d", "slowed", "sped up", "nightcore", "reaction"):
            if bad in name and bad not in want:
                score -= 15
        if score > best_score:
            best, best_score = e, score
    return _song_from_entry(best) if best else None


# ── is it a duet? ─────────────────────────────────────────────────────────────

# «feat. X», «(with X)», «(Dueto con X)»… but not «(with lyrics)» / «(con letra)»
_GUEST = re.compile(r"(?:\b(?:feat|ft)\b\.?|\bfeaturing\b|[\(\[]\s*(?:with|con|junto a)\b|\b(?:duet with|(?:a )?d[uú]o con|(?:a )?dueto con)\b)"
                    r"(?!\s*(?:the\s+)?(?:lyrics?|letra|subt|vocals?|voz|audio|orchestra|orquesta|banda)\b)\s*([^\)\]\-–—|]+)", re.I)
_DUET_WORD = re.compile(r"[\(\[][^\)\]]*\b(duet|dueto)\b[^\)\]]*[\)\]]", re.I)
_VERSION = re.compile(r"\b(remix|live|en vivo|karaoke|cover|tribute|emulation|instrumental|mix)\b", re.I)
MAX_LOOKUPS = 20        # the catalogue answers about 20 questions a minute


def spotify_artists(subtitle: str) -> list[str]:
    """Spotify puts a no-break space after the comma between artists; «Earth, Wind & Fire» has a plain one."""
    return [a.strip() for a in subtitle.split(",\u00a0") if a.strip()]


def _plain(text: str) -> str:
    t = unicodedata.normalize("NFKD", urllib.parse.unquote(text or "")).encode("ascii", "ignore").decode().lower()
    return re.sub(r"[^a-z0-9]", "", t.replace("&", ""))


def _base(title: str) -> str:
    return _plain(re.sub(r"[\(\[].*", "", title or ""))


def duet_in_title(title: str) -> tuple[bool, str]:
    """What the title itself says: «Song (feat. X)» → (True, X)."""
    m = _GUEST.search(title or "")
    if m:
        return True, m.group(1).strip(" .,")
    return bool(_DUET_WORD.search(title or "")), ""


def duet_in_catalogue(results: list[dict], artist: str, title: str) -> tuple[bool | None, str]:
    """
    iTunes' answer: «Lady Gaga & Bradley Cooper» are two artists, «Simon & Garfunkel» one — the page the artist
    links to is the whole name for a group and only the first one for two people. (None, "") = not there.
    """
    want, name = _base(title), _plain(artist)
    if not want or not name:
        return None, ""
    for r in results:
        track, who = r.get("trackName") or "", r.get("artistName") or ""
        if _base(track) != want or name not in _plain(who) or (_VERSION.search(track) and not _VERSION.search(title)):
            continue
        guest, guest_name = duet_in_title(track)
        if guest:
            return True, f"{who}, {guest_name}".strip(", ")
        m = re.search(r"/artist/([^/]+)/", r.get("artistViewUrl") or "")
        page = _plain(m.group(1)) if m else ""
        several = re.search(r",| & | x | y ", who, re.I) is not None
        # a page name that is not the start of the artist's (other alphabets) proves nothing
        return bool(several and page and page != _plain(who) and _plain(who).startswith(page)), who
    return None, ""


def _ask_catalogue(song: dict) -> tuple[bool | None, str]:
    artist = _GUEST.sub("", song["artist"]).strip()
    try:
        q = urllib.parse.urlencode({"term": f"{artist} {song['title']}", "entity": "song", "limit": 10})
        return duet_in_catalogue(json.loads(_http("https://itunes.apple.com/search?" + q, 8.0)).get("results") or [], artist, song["title"])
    except Exception:  # noqa: BLE001  (no answer: the names decide)
        return None, ""


def mark_duets(songs: list[dict], ask=_ask_catalogue) -> list[dict]:
    """Adds «duet» and «singers» (who sings) to every song: from its credits, else from iTunes' catalogue."""
    doubt = []
    for s in songs:
        title, credited = s.pop("_title", s["title"]), s.pop("_credited", None)
        artists = [a for a in s.pop("_artists", []) if a]
        s["duet"], s["singers"] = False, ""
        if credited:                                              # Spotify names every artist: nothing to ask
            s["duet"], s["singers"] = len(credited) > 1, ", ".join(credited)
            continue
        said, guest = duet_in_title(title)
        if said:
            s["duet"], s["singers"] = True, ", ".join(x for x in (_GUEST.sub("", s["artist"]).strip(), guest) if x)
            continue
        before = re.split(r"\s+[-–—]\s+", title)[0] if re.search(r"\s[-–—]\s", title) else ""
        names = artists if len(artists) > 1 else re.split(r"\s*,\s*|\s+x\s+", before, flags=re.I)
        doubt.append((s, [n for n in names if n]))
    with ThreadPoolExecutor(5) as pool:
        answers = list(pool.map(lambda d: ask(d[0]), doubt[:MAX_LOOKUPS])) + [(None, "")] * max(0, len(doubt) - MAX_LOOKUPS)
    for (s, names), (duet, who) in zip(doubt, answers):
        if duet is None:
            duet, who = len(names) > 1, ", ".join(names) if len(names) > 1 else ""
        s["duet"], s["singers"] = duet, who
    return songs


# ── lyrics (LRCLIB) ───────────────────────────────────────────────────────────

def find_lyrics(song: dict, audio: Path | None = None, manual: bool = False) -> dict:
    """LRCLIB's lyrics of the song (lyrics_lookup.find), its length measured on the audio when there is one."""
    lengths = []
    if audio is not None and audio.exists():
        try:
            lengths = lyrics_lookup.song_lengths(audio)
        except Exception:  # noqa: BLE001  (the length of the video is enough)
            pass
    return lyrics_lookup.find(song, _http, lengths, manual)


def _write_lyrics(out: Path, lyr: dict):
    (out / "lyrics.txt").write_text(lyr["plain"], encoding="utf-8")
    if lyr["synced"]:
        (out / "lyrics.lrc").write_text(lyr["synced"], encoding="utf-8")


def itunes(artist: str, title: str) -> dict:
    """Album art (600 px), album, year and genre from the iTunes catalogue (free, no key); {} when not there."""
    try:
        q = urllib.parse.urlencode({"term": f"{artist} {title}", "entity": "song", "limit": 5})
        res = json.loads(_http("https://itunes.apple.com/search?" + q)).get("results") or []
    except Exception:  # noqa: BLE001
        return {}
    a, t = artist.lower(), title.lower().split(" (")[0]
    for r in res:
        if a in (r.get("artistName") or "").lower() and t in (r.get("trackName") or "").lower():
            url = r.get("artworkUrl100") or ""
            return {"cover": url.replace("100x100bb", "600x600bb") if url else "",
                    "album": r.get("collectionName") or "", "year": (r.get("releaseDate") or "")[:4],
                    "genre": r.get("primaryGenreName") or ""}
    return {}


# ── lyrics from the video's subtitles (when LRCLIB does not have them) ────────

_NOT_SUNG = re.compile(r"^[\[\(]?\s*(música|music|musica|aplausos|applause|instrumental|risas|laughter|♪+)\s*[\]\)]?$", re.I)


def _caption_lines(data: dict) -> list[tuple[float, str]]:
    """YouTube's json3 captions → [(start s, line)]: one line per caption, the rolling repeats of the
    automatic ones and the «[Música]» marks left out."""
    out: list[tuple[float, str]] = []
    for ev in data.get("events") or []:
        if ev.get("aAppend"):
            continue
        text = "".join(seg.get("utf8", "") for seg in ev.get("segs") or [])
        for part in text.split("\n"):
            line = re.sub(r"\s+", " ", part.replace("♪", " ")).strip(" -–")
            if not line or _NOT_SUNG.match(line):
                continue
            if out and (line == out[-1][1] or out[-1][1].endswith(line)):
                continue
            out.append((ev.get("tStartMs", 0) / 1000.0, line))
    return out


def subtitles_lyrics(info: dict, prefer: tuple[str, ...] = ("es", "en")) -> dict | None:
    """The lyrics from the video's own subtitles: ones written by people first (lyric videos often have
    them), else YouTube's automatic ones in the language the video is sung in (rougher: worth checking).
    → {plain, synced, source} or None."""
    def pick(tracks: dict, auto: bool):
        if not tracks:
            return None
        keys = list(tracks)
        # the language the video is sung in; the others are translations (an English song with Spanish
        # subtitles must not get the Spanish text)
        lang = (info.get("language") or "").split("-")[0]
        same = [k for k in keys if lang and k.split("-")[0] == lang]
        if auto:
            orig = [k for k in keys if k.endswith("-orig")]
            keys = orig or same or [k for k in keys if k.split("-")[0] in prefer][:1]
        elif lang:
            keys = same
        else:
            keys.sort(key=lambda k: (k.split("-")[0] not in prefer, prefer.index(k.split("-")[0]) if k.split("-")[0] in prefer else 9))
        for k in keys:
            fmt = next((f for f in tracks[k] if f.get("ext") == "json3"), None)
            if fmt:
                return k, fmt["url"]
        return None

    for auto, tracks in ((False, info.get("subtitles") or {}), (True, info.get("automatic_captions") or {})):
        tracks = {k: v for k, v in tracks.items() if k != "live_chat"}
        got = pick(tracks, auto)
        if not got:
            continue
        try:
            lines = _caption_lines(json.loads(_http(got[1])))
        except Exception:  # noqa: BLE001
            continue
        if len(lines) < 6:
            continue
        synced = "\n".join(f"[{int(t // 60):02d}:{t % 60:05.2f}] {l}" for t, l in lines)
        return {"plain": "\n".join(l for _, l in lines), "synced": synced,
                "source": "youtube-auto" if auto else "youtube-subs"}
    return None


# ── downloading ───────────────────────────────────────────────────────────────

def fetch(song: dict, out: Path, progress, last_try: bool = True) -> dict:
    out.mkdir(parents=True, exist_ok=True)
    done = out / "info.json"
    if done.exists() and (out / "song.ogg").exists():          # downloaded on an earlier run
        info = json.loads(done.read_text(encoding="utf-8"))
        if song.get("edited"):
            info.update({k: song[k] for k in ("artist", "title")})
        if not info.get("lyrics") and not song.get("skip_lyrics"):
            progress("fetch", 82, "Buscando la letra en LRCLIB…")
            lyr = find_lyrics(info, out / "song.ogg")
            info["lyrics_note"] = lyr["note"]
            if lyr.get("plain"):
                _write_lyrics(out, lyr)
                info.update({"lyrics": True, "synced": bool(lyr["synced"]), "lyrics_source": "lrclib"})
                if not song.get("edited"):
                    info.update({"artist": lyr["artist"], "title": lyr["title"]})
        done.write_text(json.dumps(info, ensure_ascii=False, indent=1), encoding="utf-8")
        progress("fetch", 100, "Ya estaba descargada")
        return info
    if not song.get("url"):
        progress("fetch", 2, f"Buscando «{song['artist']} - {song['title']}» en YouTube…")
        hit = find_on_youtube(song["artist"], song["title"], float(song.get("duration") or 0), song.get("blocked", ""))
        if hit is None:
            raise RuntimeError("no se encontró la canción en YouTube")
        song = {**song, "url": hit["url"], "thumbnail": song.get("thumbnail") or hit["thumbnail"],
                "duration": song.get("duration") or hit["duration"]}
    import imageio_ffmpeg
    ff = imageio_ffmpeg.get_ffmpeg_exe()

    def hook(d):
        if d.get("status") == "downloading":
            tot = d.get("total_bytes") or d.get("total_bytes_estimate") or 0
            pct = 100.0 * d.get("downloaded_bytes", 0) / tot if tot else 0
            progress("fetch", 5 + 0.75 * pct, f"Descargando el audio… {pct:.0f} %")

    def download(url):
        for f in out.glob("source.*"):
            f.unlink()
        with _ydl({"skip_download": False, "extract_flat": False, "format": "bestaudio/best", "noplaylist": True,
                   "outtmpl": str(out / "source.%(ext)s"), "ffmpeg_location": ff, "progress_hooks": [hook],
                   "postprocessors": [{"key": "FFmpegExtractAudio", "preferredcodec": "vorbis", "preferredquality": "6"}]}) as y:
            return y.extract_info(url, download=True)

    try:
        info = download(song["url"])
    except Exception as e:  # noqa: BLE001  (blocked here, removed…: the same song in another upload)
        if not last_try and looks_outdated(e):       # before settling for another upload
            raise OutdatedDownloader(str(e)) from None
        progress("fetch", 4, "Ese vídeo no se puede descargar: buscando la canción en otro…")
        bad = re.search(r"(?:v=|youtu\.be/)([\w-]{11})", song["url"])
        hit = find_on_youtube(song["artist"], song["title"], float(song.get("duration") or 0), bad.group(1) if bad else "")
        if hit is None:
            raise RuntimeError(f"no se pudo descargar ({e})") from None
        info = download(hit["url"])
    src = next(iter(sorted(out.glob("source.ogg"))), None)
    if src is None:
        raise RuntimeError("yt-dlp no dejó el audio")
    shutil.move(str(src), str(out / "song.ogg"))
    song["duration"] = float(info.get("duration") or song.get("duration") or 0)

    lyr, note, source = None, "", ""
    if not song.get("skip_lyrics"):                 # the user already gave them, or wants none
        progress("fetch", 82, "Buscando la letra en LRCLIB…")
        got = find_lyrics(song, out / "song.ogg")
        note = got["note"]
        if got.get("plain"):
            lyr, source = got, "lrclib"
            if not song.get("edited"):
                song["artist"], song["title"] = got["artist"], got["title"]
        else:
            progress("fetch", 86, "LRCLIB no la tiene: probando los subtítulos del vídeo…")
            lyr = subtitles_lyrics(info)
            if lyr:
                source, note = lyr["source"], ""
    if lyr:
        _write_lyrics(out, lyr)

    progress("fetch", 92, "Descargando la carátula…")
    cover = None
    it = itunes(song["artist"], song["title"])
    for k in ("album", "year", "genre"):
        if it.get(k) and not song.get(k):
            song[k] = it[k]
    art = it.get("cover", "") if song.get("source") != "spotify" or not song.get("thumbnail") else ""
    if art or song.get("thumbnail"):
        try:
            data = _http(art or song["thumbnail"])
            ext = ".png" if data[:4] == b"\x89PNG" else ".jpg"
            if data[:4] == b"RIFF":                     # webp: the games want png / jpg
                ext = ".webp"
            cover = out / f"album{ext}"
            cover.write_bytes(data)
            if ext == ".webp":
                cover = _webp_to_jpg(cover, ff)
        except Exception:  # noqa: BLE001  (no cover is no reason to stop)
            cover = None
    if cover is not None and not art:
        _square(cover, ff)
    if not song.get("edited"):
        song["title"] = clean_title(song["title"])
        song["artist"] = all_artists(song)
    result = {**song, "audio": str(out / "song.ogg"), "lyrics": bool(lyr), "lyrics_source": source, "lyrics_note": note, "synced": bool(lyr and lyr["synced"]),
              "cover": str(cover) if cover else ""}
    (out / "info.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    progress("fetch", 100, "Descargada" + ("" if lyr or song.get("skip_lyrics") else " (sin letra ni en LRCLIB ni en los subtítulos)"))
    return result


def _webp_to_jpg(path: Path, ff: str) -> Path | None:
    import subprocess
    jpg = path.with_suffix(".jpg")
    subprocess.run([ff, "-y", "-loglevel", "error", "-i", str(path), str(jpg)], check=False)
    path.unlink(missing_ok=True)
    return jpg if jpg.exists() else None


def _square(path: Path, ff: str):
    """YouTube thumbnails are 16:9 with bars: the centre square, 512 px (what the games show)."""
    import subprocess
    tmp = path.with_name("album_sq" + path.suffix)
    subprocess.run([ff, "-y", "-loglevel", "error", "-i", str(path), "-vf",
                    "crop='min(iw,ih)':'min(iw,ih)',scale=512:512", str(tmp)], check=False)
    if tmp.exists() and tmp.stat().st_size > 0:
        tmp.replace(path)
