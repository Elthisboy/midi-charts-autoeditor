"""
Fretformer 3 (Autochart 0.3, github.com/dvar0/autochart): guitar, bass and Pro Drums from the full mix.

Bench (tools/bench: run_ff3.py, evaluate.py, bass_bench.py, drum_eval.py; mix as a user brings it,
official charts as reference):
    guitar (8 songs)            onsets F1 0.71, exact chords 0.33  — own model 0.70 / 0.14, Fretformer 2
                                + arcade 0.60 / 0.14: the default guitar
    drums (8 + 16 songs)        F1 0.95 / 0.87, exact pads 0.82 / 0.56 — own model 0.95 / 0.88, 0.76 / 0.47
                                (STRUM 0.69 / 0.55): the default drums
    bass (16 cumbia / r&r)      F1 0.86, colours 0.34, exact 2-beat figures 0.35 — own model 0.87, 0.27,
                                0.56: an option (the own model stays the default)
    vocals (8 songs)            onsets 0.87 but melody 0.59 (ours 0.81 / 0.77): not used
Each part takes 10–45 s with the graphics card (WebGPU).

Licences: the Autochart engine is AGPL-3.0; Fretformer 3 weights are under the Fretformer 3 Model
License 1.0 (non-commercial, "Built with Autochart"). Nothing of theirs ships with this program: the
first use downloads the engine source (pinned commit) and the models from their own hosts onto the
user's machine — or reads the models of an installed Autochart (%LOCALAPPDATA%\\Autochart\\Models)
without touching them.

Needs Node.js (node + npm on PATH). There is no ffmpeg here: the engine's audio decoding is pointed
at ffmpeg_shim.py (soundfile + soxr) through MLE_FFMPEG_SHIM, after a two-line patch of its
audioDecode.cjs made at install time.
"""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.request
import zipfile
from pathlib import Path

import verify

AUTOCHART_SHA = "7827eb3f9abb5efba9ac96630f66a6631cd3dbcb"      # Autochart 0.3.0, 2026-12-08
SOURCE_ZIP = f"https://codeload.github.com/dvar0/autochart/zip/{AUTOCHART_SHA}"
MARKER = ".mle-autochart"
HERE = Path(__file__).resolve().parent
GENERATORS = {"guitar": "autochart.fretformer.v3-guitar-onnx", "bass": "autochart.fretformer.v3-bass-onnx",
              "drums": "autochart.fretformer.v3-drums-onnx"}
TRACKS = {"guitar": "ExpertSingle", "bass": "ExpertDoubleBass", "drums": "ExpertDrums"}
PACK_MB = {"guitar": 710, "bass": 600, "drums": 680}
NAME_ES = {"guitar": "la guitarra", "bass": "el bajo", "drums": "la batería"}


def root(ai_root: Path) -> Path:
    return Path(os.environ.get("MLE_AUTOCHART_DIR") or (ai_root / "autochart"))


NODE_VERSION = "24.21.0"
NODE_SHA256 = "158f7685b44de51f6c0df1d153526cbcd3e1bc739a8dfc607721cef75de9e541"      # node-v24.21.0-win-x64.zip


def own_node(ai_root: Path) -> Path:
    return ai_root / "node" / f"node-v{NODE_VERSION}-win-x64"


def install_node(ai_root: Path):
    """A Node.js of our own next to the engine, for a computer that has none (nothing is installed in Windows)."""
    home = own_node(ai_root)
    if home.exists():
        shutil.rmtree(home)
    tmp = verify.fetch(f"https://nodejs.org/dist/v{NODE_VERSION}/{home.name}.zip", home.parent / "node.zip", NODE_SHA256)
    part = home.parent / "unpack.part"
    shutil.rmtree(part, ignore_errors=True)
    with zipfile.ZipFile(tmp) as z:
        z.extractall(part)
    (part / home.name).rename(home)
    shutil.rmtree(part, ignore_errors=True)
    tmp.unlink(missing_ok=True)
    if node_ok():
        raise RuntimeError("Node.js se ha descargado, pero no se puede usar")


def node_ok() -> str | None:
    """Why Fretformer cannot run here (None = it can). The user's Node.js first, then the installer's."""
    home = own_node(Path(os.environ.get("MLE_AI_DIR") or Path(sys.prefix).parent))
    if not shutil.which("node") and (home / "node.exe").exists():
        os.environ["PATH"] = f"{home}{os.pathsep}{os.environ.get('PATH', '')}"
    if not shutil.which("node") or not (shutil.which("npm") or shutil.which("npm.cmd")):
        return "Fretformer necesita Node.js y no está instalado: ponlo desde IA → Instalar la IA (o desde nodejs.org)"
    return None


def installed_autochart_models() -> Path | None:
    """The models folder of an Autochart the user installed (read, never written)."""
    p = Path(os.environ.get("LOCALAPPDATA", "")) / "Autochart" / "Models"
    return p if p.is_dir() else None


def _components(src: Path, part: str) -> list[dict]:
    cat = json.loads((src / "engine" / "catalog.json").read_text(encoding="utf-8"))
    comps = {c["id"]: c for c in cat.get("components", [])}
    main = next(c for c in comps.values() if GENERATORS[part] in (c.get("generatorIds") or []))
    return [main] + [comps[r] for r in main.get("requires", []) if r in comps]


def models_complete(src: Path, folder: Path, part: str) -> bool:
    """Every model file the part needs is in the folder with its catalogued size (a download cut
    halfway leaves a short or missing file; 2026-11 that made every run fail silently)."""
    try:
        for comp in _components(src, part):
            for f in comp.get("files", []):
                if f.get("source") != "remote":
                    continue
                p = folder / f["path"]
                if not p.exists() or p.stat().st_size != int(f["size"]):
                    return False
        return True
    except Exception:  # noqa: BLE001
        return False


def clean_cache(base: Path):
    """The engine keeps a decoded copy of every song it hears and a folder per job; each song runs once,
    so all of it goes after every song."""
    shutil.rmtree(base / "cache", ignore_errors=True)
    shutil.rmtree(base / "projects", ignore_errors=True)


def _patch_decoder(src: Path):
    """The engine spawns ffmpeg to decode audio; with MLE_FFMPEG_SHIM set it runs our shim instead."""
    p = src / "engine" / "lib" / "onnx" / "audioDecode.cjs"
    s = p.read_text(encoding="utf-8")
    if "MLE_FFMPEG_SHIM" in s:
        return
    old = """  const bin = resolveFfmpegPath();
  return new Promise((resolve, reject) => {
    const child = spawn(bin, args, { stdio: ["pipe", "pipe", "pipe"] });"""
    new = """  const shim = String(process.env.MLE_FFMPEG_SHIM || "");
  const [bin, pre] = shim ? [shim.split("|")[0], [shim.split("|")[1]]] : [resolveFfmpegPath(), []];
  return new Promise((resolve, reject) => {
    const child = spawn(bin, [...pre, ...args], { stdio: ["pipe", "pipe", "pipe"] });"""
    if old not in s:
        raise RuntimeError("audioDecode.cjs ha cambiado: no se pudo preparar el motor de Autochart")
    p.write_text(s.replace(old, new), encoding="utf-8")


def source_ready(base: Path) -> bool:
    try:
        return (base / "src" / "package.json").exists() and \
            json.loads((base / MARKER).read_text(encoding="utf-8")).get("sha") == AUTOCHART_SHA
    except (OSError, ValueError):
        return False


def install_source(base: Path, progress) -> Path:
    """Engine source at the pinned commit + its Node dependencies (models come with the first run)."""
    src = base / "src"
    if source_ready(base):
        return src
    base.mkdir(parents=True, exist_ok=True)
    progress("fretformer", 2, "Descargando el motor de Autochart (Fretformer 3)…")
    tmp = base / "src.zip.part"
    urllib.request.urlretrieve(SOURCE_ZIP, tmp)
    (base / MARKER).unlink(missing_ok=True)
    if src.exists():
        shutil.rmtree(src)
    with zipfile.ZipFile(tmp) as z:
        top = z.namelist()[0].split("/")[0]
        z.extractall(base)
    tmp.unlink(missing_ok=True)
    (base / top).rename(src)
    _patch_decoder(src)
    progress("fretformer", 6, "Instalando las dependencias del motor (npm)…")
    npm = shutil.which("npm.cmd") or shutil.which("npm") or "npm"
    p = subprocess.run([npm, "install", "--omit=dev", "--no-audit", "--no-fund"], cwd=str(src),
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    if p.returncode:
        raise RuntimeError(f"npm install falló: {p.stderr[-600:]}")
    (base / MARKER).write_text(json.dumps({"sha": AUTOCHART_SHA}), encoding="utf-8")
    return src


def generate_parts(mix_wav: Path, ai_root: Path, progress, parts: list[str], difficulty: str = "expert") -> dict:
    """Fretformer 3 on the mix for each part: {part: rows} ({t, len, lane, hopo, tap} for guitar and
    bass; {t, len, lane, vel, tom} for drums). A part that fails is left out, with its error under
    "errors". The models come from an installed Autochart when it has them, else they are downloaded
    once into <ai>/autochart/models (≈ 0.6–0.7 GB per part)."""
    why = node_ok()
    if why:
        raise RuntimeError(why)
    base = root(ai_root)
    src = install_source(base, progress)
    env = os.environ.copy()
    env["MLE_FFMPEG_SHIM"] = f"{sys.executable}|{HERE / 'ffmpeg_shim.py'}"
    out: dict = {"errors": {}}
    try:
        for part in parts:
            own = base / "models"
            theirs = installed_autochart_models()
            if theirs and models_complete(src, theirs, part):
                folder, install = theirs, False
            else:
                folder, install = own, not models_complete(src, own, part)
            args = ["node", "scripts/smoke-generate.cjs", "--audio", str(mix_wav),
                    "--user-data", str(base / "user"), "--models-folder", str(folder),
                    "--cache-folder", str(base / "cache"), "--projects-folder", str(base / "projects"),
                    "--hardware", "auto", "--difficulty", difficulty, "--generator", GENERATORS[part],
                    "--min-partials", "0", "--min-note-partials", "0"]
            if not install:
                args.insert(2, "--skip-install")
            progress("fretformer", 10, f"Descargando Fretformer 3 para {NAME_ES[part]} (≈ {PACK_MB[part]} MB, solo la primera vez)…"
                     if install else f"Fretformer 3: escuchando {NAME_ES[part]}…")
            try:
                chart = _run(args, src, env, progress, part)
                out[part] = read_drums(chart) if part == "drums" else read_chart(chart, TRACKS[part])
            except Exception as e:  # noqa: BLE001
                out["errors"][part] = str(e)
        return out
    finally:
        clean_cache(base)


DEAF_S = 2.5            # the models miss what sounds this close to the start of the file
OPENING_S, QUIET_S = 25.0, 3.0


def first_sound(y, sr: int) -> float:
    """Seconds to the first thing that is heard (25 dB under the loudest of the opening)."""
    import numpy as np
    hop = max(1, sr // 50)
    m = np.abs(y).mean(axis=1) if y.ndim > 1 else np.abs(y)
    level = np.sqrt(np.add.reduceat(m ** 2, np.arange(0, len(m), hop)) / hop)
    top = float(level.max(initial=0.0))
    return float(np.argmax(level > top * 10 ** (-25 / 20)) * hop / sr) if top > 1e-4 else 1e9


def opening(mix_wav: Path, ai_root: Path, progress, rows: dict) -> dict:
    """
    What each part plays before the first note Fretformer wrote, when the song sounds from the very start: a chord at
    0.3 s is lost because nothing comes before it. The first seconds are heard again with silence in front, and only
    the notes before the first one are taken (with silence before the whole song it writes far fewer notes).
    Changes rows; {part: how many attacks}.
    """
    import numpy as np
    import soundfile as sf
    with sf.SoundFile(str(mix_wav)) as f:
        sr = f.samplerate
        y = f.read(int(OPENING_S * sr), dtype="float32", always_2d=True)
    t0 = first_sound(y, sr)
    late = [p for p, r in rows.items() if p != "errors" and r and t0 < DEAF_S and min(x["t"] for x in r) > t0 * 1000 + 400]
    if not late:
        return {}
    folder = Path(tempfile.mkdtemp(prefix="mle_opening_"))
    try:
        wav = folder / "opening.wav"
        sf.write(str(wav), np.concatenate([np.zeros((int(QUIET_S * sr), y.shape[1]), np.float32), y]), sr)
        res = generate_parts(wav, ai_root, progress, late)
    finally:
        shutil.rmtree(folder, ignore_errors=True)
    out = {}
    for p in late:
        first = min(x["t"] for x in rows[p])
        early = [{**x, "t": x["t"] - QUIET_S * 1000} for x in res.get(p) or []]
        early = [x for x in early if 0 <= x["t"] < min(first - 100, (t0 + DEAF_S) * 1000)]
        for x in early:                                     # it does not ring over the first note there was
            x["len"] = min(x["len"], max(0, first - 60 - x["t"]))
        if early:
            rows[p] = early + rows[p]
            out[p] = len({x["t"] for x in early})
    return out


def generate(mix_wav: Path, ai_root: Path, progress, difficulty: str = "expert") -> Path:
    """The guitar as a .chart (kept for callers that read the file)."""
    rows = generate_parts(mix_wav, ai_root, progress, ["guitar"], difficulty)
    if "guitar" not in rows:
        raise RuntimeError(rows["errors"].get("guitar", "sin guitarra"))
    keep = Path(tempfile.gettempdir()) / f"mle_fretformer_{os.getpid()}.json"
    keep.write_text(json.dumps(rows["guitar"]), encoding="utf-8")
    return keep


def _run(args: list, src: Path, env: dict, progress, part: str) -> Path:
    proc = subprocess.Popen(args, cwd=str(src), env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            text=True, encoding="utf-8", errors="replace")
    chart, tail = None, []
    stages = {"demucs": (20, "Fretformer 3: separando instrumentos…"), "timing": (45, "Fretformer 3: leyendo el pulso…"),
              "transcription": (55, f"Fretformer 3: escribiendo {NAME_ES[part]}…"), "chart": (90, "Fretformer 3: chart escrito")}
    for line in proc.stdout:
        line = line.rstrip()
        tail = (tail + [line])[-30:]
        m = re.search(r"chart: wrote (.+?notes\.chart)", line)
        if m:
            chart = Path(m.group(1).strip())
        m = re.search(r"stage (\w+): \{\"status\":\"running\"", line)
        if m and m.group(1) in stages:
            progress("fretformer", *stages[m.group(1)])
        if "install " in line and "%" in line:
            pm = re.search(r"install (\d+)%", line)
            if pm:
                progress("fretformer", 10 + int(pm.group(1)) * 0.1, f"Descargando los modelos de Fretformer 3… {pm.group(1)} %")
    proc.wait()
    if not chart or not chart.exists():
        raise RuntimeError("Fretformer 3 no terminó: " + " | ".join(t for t in tail[-6:] if t))
    return chart


# ── reading its .chart ───────────────────────────────────────────────────

def _timing(text: str):
    import bisect
    blocks = dict(re.findall(r"\[(\w+)\]\s*\{(.*?)\n\}", text, re.S))
    m = re.search(r"Resolution\s*=\s*(\d+)", blocks.get("Song", ""))
    res = int(m.group(1)) if m else 192
    tempos = []
    for line in blocks.get("SyncTrack", "").splitlines():
        mm = re.match(r"\s*(\d+)\s*=\s*B\s+(\d+)", line)
        if mm:
            tempos.append((int(mm.group(1)), 60_000_000_000.0 / int(mm.group(2))))   # µs per beat
    tempos = sorted(tempos) or [(0, 500_000.0)]
    if tempos[0][0]:
        tempos.insert(0, (0, tempos[0][1]))
    acc = [0.0]
    for (t0, us), (t1, _) in zip(tempos, tempos[1:]):
        acc.append(acc[-1] + (t1 - t0) * us / 1000.0 / res)
    ticks = [t for t, _ in tempos]

    def ms(tick):
        i = max(0, bisect.bisect_right(ticks, tick) - 1)
        return acc[i] + (tick - tempos[i][0]) * tempos[i][1] / 1000.0 / res
    return blocks, ms


NATURAL_HOPO = 65 / 192          # beats: a single note this close to another colour is a HOPO by itself in a .chart


def play_states(onsets: dict[int, set], res: int, forced: set, taps: set) -> dict[int, dict]:
    """How the game plays each tick of a .chart. «N 5» does not mean HOPO: it turns the natural state
    around, so on a note that already was a HOPO it asks for a strum. {tick: {hopo, tap, strum, force}}:
    strum = it would be a HOPO by itself but the chart wants it strummed; force = a HOPO only because
    of its marker (what the markers of a .mid say, and what the reducer was trained on)."""
    out, prev = {}, None
    shown = lambda lanes: {0 if l == 7 else l for l in lanes}    # open notes go to green
    for tick in sorted(onsets):
        lanes = onsets[tick]
        natural = (prev is not None and len(lanes) == 1 and lanes != onsets[prev]
                   and tick - prev <= NATURAL_HOPO * res)
        tap = tick in taps
        hopo = natural != (tick in forced) or tap
        if natural and hopo and not tap and shown(lanes) == shown(onsets[prev]):
            hopo = False                                         # open → green ends up as the same colour twice
        out[tick] = {"hopo": hopo, "tap": tap, "strum": natural and not hopo, "force": hopo and not natural}
        prev = tick
    return out


def read_chart(path: Path, track: str = "ExpertSingle") -> list[dict]:
    """Notes of one track in ms: [{t, len, lane, hopo, tap, strum, force}] (open notes go to green; the
    flags are play_states'). A json written by generate() reads back as it was."""
    if path.suffix == ".json":
        return json.loads(path.read_text(encoding="utf-8"))
    blocks, ms = _timing(path.read_text(encoding="utf-8-sig", errors="replace"))
    notes, forced, taps = [], set(), set()
    for line in blocks.get(track, "").splitlines():
        mm = re.match(r"\s*(\d+)\s*=\s*N\s+(\d+)\s+(\d+)", line)
        if not mm:
            continue
        tick, lane, ln = int(mm.group(1)), int(mm.group(2)), int(mm.group(3))
        if lane == 5:
            forced.add(tick)
        elif lane == 6:
            taps.add(tick)
        elif lane <= 4 or lane == 7:
            notes.append((tick, lane, ln))
    onsets: dict[int, set] = {}
    for tick, lane, _ in notes:
        onsets.setdefault(tick, set()).add(lane)
    m = re.search(r"Resolution\s*=\s*(\d+)", blocks.get("Song", ""))
    states = play_states(onsets, int(m.group(1)) if m else 192, forced, taps)
    out = []
    for tick, lane, ln in sorted({(t, 0 if l == 7 else l, ln) for t, l, ln in notes}):
        t = ms(tick)
        out.append({"t": round(t, 1), "len": round(ms(tick + ln) - t, 1) if ln else 0.0, "lane": lane,
                    **states[tick]})
    return out


def read_drums(path: Path) -> list[dict]:
    """ExpertDrums as rows {t, len, lane, vel, tom}: 0 kick … 4 green; on yellow / blue / green a
    cymbal marker (66-68) makes it a cymbal, else it is a tom (Clone Hero pro drums)."""
    blocks, ms = _timing(path.read_text(encoding="utf-8-sig", errors="replace"))
    notes = [(int(t), int(n)) for t, n in re.findall(r"(\d+)\s*=\s*N\s+(\d+)\s+\d+", blocks.get("ExpertDrums", ""))]
    cym = {(t, n - 64) for t, n in notes if 66 <= n <= 68}
    return [{"t": round(ms(t), 1), "len": 0.0, "lane": lane, "vel": 100, "tom": lane >= 2 and (t, lane) not in cym}
            for t, lane in sorted(set(notes)) if lane <= 4]
