"""
A song from a link: YouTube / YouTube Music videos and playlists, Spotify tracks, albums and playlists.

    resolve(url)                       → [{title, artist, album, duration, url | query, thumbnail, source}]
    fetch(song, out_dir, progress)     → out_dir/song.ogg, album.jpg, lyrics.txt (+ lyrics.lrc), info.json

Spotify does not hand out its audio (it is encrypted): from its links only the names and durations are
read (the public embed page, no account needed) and the audio is looked up on YouTube. The lyrics come
from LRCLIB (lrclib.net: free, no key), with the line times when it has them.

Needs yt-dlp and imageio-ffmpeg in the AI environment (the editor installs them the first time).
"""
from __future__ import annotations

import json
import re
import shutil
import urllib.parse
import urllib.request
from pathlib import Path

UA = "MidiLyricEditor (https://lrclib.net client)"

# words a video title adds to the song's name
_NOISE = re.compile(
    r"\s*[\(\[\{][^\)\]\}]*\b(official|oficial|video|vídeo|audio|lyrics?|letra|visualizer|visualiser|hd|hq|4k|"
    r"remaster(ed)?|mv|clip|en vivo|live)\b[^\)\]\}]*[\)\]\}]",
    re.I)
_FEAT = re.compile(r"\s*[\(\[]?\s*\b(feat\.?|ft\.?|featuring|con)\s+[^\)\]]*[\)\]]?", re.I)


def clean_title(t: str) -> str:
    t = _NOISE.sub("", t or "")
    t = re.sub(r"\s*[|｜]\s*.*$", "", t)                # «Song | Channel extras»
    return re.sub(r"\s{2,}", " ", t).strip(" -–—")


def split_artist_title(text: str, uploader: str = "") -> tuple[str, str]:
    """«Artist - Title (Official Video)» → (Artist, Title); otherwise the uploader («X - Topic» → X)."""
    t = clean_title(text)
    m = re.match(r"^(.+?)\s+[-–—]\s+(.+)$", t)
    if m:
        return m.group(1).strip(), m.group(2).strip()
    up = re.sub(r"\s*-\s*Topic$", "", uploader or "").strip()
    up = re.sub(r"(VEVO|Official)$", "", up, flags=re.I).strip()
    return up, t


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
    thumbs = e.get("thumbnails") or []
    return {"title": clean_title(_FEAT.sub("", title)), "artist": artist.split(",")[0].strip(), "album": e.get("album") or "",
            "duration": float(e.get("duration") or 0), "url": url, "query": "",
            "thumbnail": e.get("thumbnail") or (thumbs[-1]["url"] if thumbs else ""), "source": "youtube"}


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
                    "album": "", "duration": (entity.get("duration") or 0) / 1000.0})
    else:
        for t in tracks:
            out.append({"title": t.get("title") or "", "artist": (t.get("subtitle") or "").split(",")[0].strip(),
                        "album": entity.get("name", "") if kind == "album" else "", "duration": (t.get("duration") or 0) / 1000.0})
    cover = ""
    imgs = _find(entity, "sources") or []
    if imgs:
        cover = max(imgs, key=lambda i: i.get("width") or 0).get("url", "")
    for s in out:
        s.update({"title": clean_title(_FEAT.sub("", s["title"])), "url": "", "thumbnail": cover if kind != "playlist" else "",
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


def resolve(url: str) -> list[dict]:
    url = url.strip()
    if "spotify.com" in url:
        return spotify(url)
    try:
        with _ydl() as y:
            info = y.extract_info(url, download=False)
    except Exception as e:  # noqa: BLE001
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


# ── lyrics (LRCLIB) ───────────────────────────────────────────────────────────

def lrclib(artist: str, title: str, album: str = "", duration: float = 0) -> dict | None:
    """{plain, synced} from lrclib.net, or None. Exact match first, then a search near the same length."""
    q = {"artist_name": artist, "track_name": title}
    if album:
        q["album_name"] = album
    if duration:
        q["duration"] = str(int(round(duration)))
    try:
        r = json.loads(_http("https://lrclib.net/api/get?" + urllib.parse.urlencode(q)))
        if r.get("plainLyrics") and not r.get("instrumental"):
            return {"plain": r["plainLyrics"], "synced": r.get("syncedLyrics") or ""}
    except Exception:  # noqa: BLE001  (404 = not found)
        pass
    try:
        hits = json.loads(_http("https://lrclib.net/api/search?" + urllib.parse.urlencode({"track_name": title, "artist_name": artist})))
    except Exception:  # noqa: BLE001
        return None
    hits = [h for h in hits if h.get("plainLyrics") and not h.get("instrumental")]
    if not hits:
        return None
    if duration:
        hits.sort(key=lambda h: abs(float(h.get("duration") or 0) - duration))
        if abs(float(hits[0].get("duration") or 0) - duration) > 12:
            return None                                            # another version of the song
    return {"plain": hits[0]["plainLyrics"], "synced": hits[0].get("syncedLyrics") or ""}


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

def fetch(song: dict, out: Path, progress) -> dict:
    out.mkdir(parents=True, exist_ok=True)
    done = out / "info.json"
    if done.exists() and (out / "song.ogg").exists():          # downloaded on an earlier run
        progress("fetch", 100, "Ya estaba descargada")
        return json.loads(done.read_text(encoding="utf-8"))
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

    progress("fetch", 82, "Buscando la letra en LRCLIB…")
    lyr = lrclib(song["artist"], song["title"], song.get("album", ""), song["duration"])
    if not lyr and song["artist"]:
        # «Canción - Artista» titles: the names the other way round
        lyr = lrclib(song["title"], song["artist"], "", song["duration"])
        if lyr:
            song["artist"], song["title"] = song["title"], song["artist"]
    source = "lrclib" if lyr else ""
    if not lyr:
        progress("fetch", 86, "LRCLIB no la tiene: probando los subtítulos del vídeo…")
        lyr = subtitles_lyrics(info)
        source = lyr["source"] if lyr else ""
    if lyr:
        (out / "lyrics.txt").write_text(lyr["plain"], encoding="utf-8")
        if lyr["synced"]:
            (out / "lyrics.lrc").write_text(lyr["synced"], encoding="utf-8")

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
    result = {**song, "audio": str(out / "song.ogg"), "lyrics": bool(lyr), "lyrics_source": source, "synced": bool(lyr and lyr["synced"]),
              "cover": str(cover) if cover else ""}
    (out / "info.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    progress("fetch", 100, "Descargada" + ("" if lyr else " (sin letra ni en LRCLIB ni en los subtítulos)"))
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
