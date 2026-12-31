"""
The application icon (MidiLyricEditor/Assets/app.ico + app.png), our own drawing: the light outline of a
microphone on a five-lane highway in the fret colours. Small sizes (≤ 32 px) use a simpler drawing with a
bigger microphone and no lines between the lanes. The site's copies come from the same drawing (--web).

    python make_app_icon.py [out_dir] [--sheet preview.png] [--web web_dir]
"""
from __future__ import annotations

import io
import struct
import sys
from pathlib import Path

from PIL import Image, ImageChops, ImageDraw, ImageFilter

LANES = [(30, 224, 92), (255, 48, 66), (255, 214, 20), (26, 132, 255), (255, 132, 16)]
BLACK, LIGHT = (15, 15, 14), (246, 244, 234)
S = 1024
SIZES = (256, 128, 64, 48, 40, 32, 24, 20, 16)


def shape(fn):
    m = Image.new("L", (S, S), 0)
    fn(ImageDraw.Draw(m))
    return m


def paint(img, mask, fill):
    layer = Image.new("RGBA", (S, S), fill + (255,) if len(fill) == 3 else fill)
    layer.putalpha(ImageChops.multiply(layer.getchannel("A"), mask))
    img.alpha_composite(layer)


def draw(small: bool) -> Image.Image:
    # the tile: a key of the mixing desk, with a dark lower edge and a thin light on top
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    paint(img, shape(lambda d: d.rounded_rectangle((32, 32, 992, 992), 150, fill=255)), (27, 28, 26))
    face = shape(lambda d: d.rounded_rectangle((44, 44, 980, 956), 140, fill=255))
    paint(img, face, (38, 38, 36))
    paint(img, ImageChops.subtract(face, ImageChops.offset(face, 0, 10)), (255, 255, 255, 60))

    # the highway, edge to edge
    cx, top, bot = S / 2, 44, 956
    th, bh = (300, 620) if small else (250, 620)
    for i, c in enumerate(LANES):
        f0, f1 = i / 5 * 2 - 1, (i + 1) / 5 * 2 - 1
        lane = shape(lambda d: d.polygon([(cx + f0 * th, top), (cx + f1 * th, top), (cx + f1 * bh, bot), (cx + f0 * bh, bot)], fill=255))
        paint(img, ImageChops.multiply(lane, face), c)
    if not small:
        for i in range(1, 5):
            f = i / 5 * 2 - 1
            line = shape(lambda d: d.polygon([(cx + f * th - 5, top), (cx + f * th + 5, top), (cx + f * bh + 12, bot), (cx + f * bh - 12, bot)], fill=255))
            paint(img, ImageChops.multiply(line, face), BLACK)

    # the microphone: head, ring and handle, with a black edge that lifts it off the colours
    k, cy = (1.12 if small else 0.9), (506 if small else 508)
    head = shape(lambda d: d.ellipse((cx - 170 * k, cy - 365 * k, cx + 170 * k, cy - 25 * k), fill=255))
    head = ImageChops.multiply(head, shape(lambda d: d.rectangle((0, 0, S, cy - 82 * k), fill=255)))
    ring = shape(lambda d: d.rounded_rectangle((cx - 128 * k, cy - 62 * k, cx + 128 * k, cy - 16 * k), 18 * k, fill=255))
    body = shape(lambda d: d.polygon([(cx - 88 * k, cy + 6 * k), (cx + 88 * k, cy + 6 * k), (cx + 58 * k, cy + 365 * k), (cx - 58 * k, cy + 365 * k)], fill=255))
    mic = ImageChops.lighter(ImageChops.lighter(head, ring), body)
    edge = mic.filter(ImageFilter.GaussianBlur(20)).point(lambda v: min(255, int(v * 255 / 20)))
    paint(img, ImageChops.multiply(edge, face), BLACK)
    paint(img, mic, LIGHT)
    if not small:   # the mesh, which tells a microphone from an ice cream; and its switch
        def mesh(d):
            for n in range(-6, 7):
                x, y, r = cx + n * 62 * k, cy - 195 * k, 200 * k
                d.line([(x - r, y - r), (x + r, y + r)], fill=255, width=int(13 * k))
                d.line([(x + r, y - r), (x - r, y + r)], fill=255, width=int(13 * k))
        paint(img, ImageChops.multiply(shape(mesh), head), (112, 110, 102))
        paint(img, shape(lambda d: d.rounded_rectangle((cx - 17 * k, cy + 66 * k, cx + 17 * k, cy + 146 * k), 17 * k, fill=255)), BLACK)
    return img


def main():
    args = [a for a in sys.argv[1:]]
    sheet = None
    if "--sheet" in args:
        i = args.index("--sheet"); sheet = Path(args[i + 1]); del args[i:i + 2]
    web = None
    if "--web" in args:
        i = args.index("--web"); web = Path(args[i + 1]); del args[i:i + 2]
    out = Path(args[0]) if args else Path(__file__).resolve().parents[2] / "MidiLyricEditor" / "Assets"
    out.mkdir(parents=True, exist_ok=True)
    big, tiny = draw(False), draw(True)
    frames = [(big if s > 32 else tiny).resize((s, s), Image.LANCZOS) for s in SIZES]
    # written by hand: Pillow's ico writer rescales one picture, and we want two drawings
    blobs = []
    for f in frames:
        b = io.BytesIO(); f.save(b, "PNG"); blobs.append(b.getvalue())
    offset = 6 + 16 * len(frames)
    head = struct.pack("<HHH", 0, 1, len(frames))
    for f, b in zip(frames, blobs):
        head += struct.pack("<BBBBHHII", f.width % 256, f.height % 256, 0, 0, 1, 32, len(b), offset)
        offset += len(b)
    (out / "app.ico").write_bytes(head + b"".join(blobs))
    big.resize((512, 512), Image.LANCZOS).save(out / "app.png")
    if web:
        for name, size in (("src/assets/icono.png", 512), ("public/favicon.png", 64), ("public/apple-touch-icon.png", 180)):
            big.resize((size, size), Image.LANCZOS).save(web / name)
    if sheet:
        w = Image.new("RGBA", (1100, 420), (32, 34, 44, 255))
        ImageDraw.Draw(w).rectangle((0, 300, 1100, 420), fill=(240, 240, 244, 255))
        x = 20
        for f in frames:
            w.alpha_composite(f, (x, 20)); x += f.width + 18
        x = 20
        for f in frames[2:]:
            w.alpha_composite(f, (x, 330)); x += f.width + 18
        w.save(sheet)


if __name__ == "__main__":
    main()
