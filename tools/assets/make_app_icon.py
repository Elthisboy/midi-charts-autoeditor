"""
The application icon (MidiLyricEditor/Assets/app.ico + app.png), our own drawing: a karaoke microphone
standing on a five-lane highway, with a gem in each lane colour. Small sizes (≤ 32 px) use a simpler
drawing, because the lanes and the gem wells turn to mud there.

    python make_app_icon.py [out_dir] [--sheet preview.png]
"""
from __future__ import annotations

import io
import struct
import sys
from pathlib import Path

from PIL import Image, ImageChops, ImageDraw, ImageFilter

LANES = [(60, 205, 95), (235, 70, 80), (245, 205, 50), (60, 130, 245), (245, 140, 50)]
S = 1024
SIZES = (256, 128, 64, 48, 40, 32, 24, 20, 16)


def vgrad(size, top, bottom):
    g = Image.linear_gradient("L").resize((size, size))
    return Image.composite(Image.new("RGB", (size, size), bottom), Image.new("RGB", (size, size), top), g).convert("RGBA")


def shape(fn):
    m = Image.new("L", (S, S), 0)
    fn(ImageDraw.Draw(m))
    return m


def paint(img, mask, fill):
    layer = fill.copy() if isinstance(fill, Image.Image) else Image.new("RGBA", (S, S), fill + (255,) if len(fill) == 3 else fill)
    layer.putalpha(ImageChops.multiply(layer.getchannel("A"), mask))
    img.alpha_composite(layer)


def draw(small: bool) -> Image.Image:
    tile = shape(lambda d: d.rounded_rectangle((24, 24, S - 24, S - 24), 220, fill=255))
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    paint(img, tile, vgrad(S, (92, 84, 178), (26, 28, 58)))

    # the highway: five lanes to a far edge near the top
    top_y, bot_y, th, bh = 300, S, (150 if not small else 190), 470
    cx = S / 2
    road = shape(lambda d: d.polygon([(cx - th, top_y), (cx + th, top_y), (cx + bh, bot_y), (cx - bh, bot_y)], fill=255))
    road = ImageChops.multiply(road, tile)
    paint(img, road, (14, 16, 32))
    for i, c in enumerate(LANES):
        f0, f1 = i / 5 * 2 - 1, (i + 1) / 5 * 2 - 1
        lane = shape(lambda d: d.polygon([(cx + f0 * th, top_y), (cx + f1 * th, top_y), (cx + f1 * bh, bot_y), (cx + f0 * bh, bot_y)], fill=255))
        paint(img, ImageChops.multiply(lane, tile), c + (255 if small else 95,))
        if not small and i:
            sep = shape(lambda d: d.line([(cx + f0 * th, top_y), (cx + f0 * bh, bot_y)], fill=150, width=6))
            paint(img, ImageChops.multiply(sep, tile), (210, 216, 245))

    # one gem per lane on the strikeline
    if not small:
        y = 850
        half = th + (bh - th) * (y - top_y) / (bot_y - top_y)
        for i, c in enumerate(LANES):
            x, r = cx + ((i + 0.5) / 5 * 2 - 1) * half, half / 5 * 0.86
            e = lambda k, dy=0: (x - r * k, y + dy - r * 0.6 * k, x + r * k, y + dy + r * 0.6 * k)
            dark = tuple(int(v * 0.45) for v in c)
            for box, col in ((e(1, 26), dark), (e(1), (244, 246, 252)), (e(0.84), c), (e(0.5), (20, 22, 34)), (e(0.24), (250, 250, 255))):
                paint(img, shape(lambda d: d.ellipse(box, fill=255)), col)

    # the microphone, tilted, with a soft shadow
    def mic(d_head, d_neck, d_body):
        k = 1.18 if small else 1.0
        hx, hy, r = cx, 330 if not small else 360, 190 * k
        d_head.ellipse((hx - r, hy - r, hx + r, hy + r), fill=255)
        d_neck.rounded_rectangle((hx - 150 * k, hy + r - 62 * k, hx + 150 * k, hy + r + 18 * k), 30, fill=255)
        d_body.polygon([(hx - 118 * k, hy + r + 10), (hx + 118 * k, hy + r + 10), (hx + 66 * k, hy + r + 250 * k), (hx - 66 * k, hy + r + 250 * k)], fill=255)
        return hx, hy, r
    head, neck, body = (Image.new("L", (S, S), 0) for _ in range(3))
    hx, hy, r = mic(ImageDraw.Draw(head), ImageDraw.Draw(neck), ImageDraw.Draw(body))
    grille = Image.new("L", (S, S), 0)
    if not small:
        g = ImageDraw.Draw(grille)
        for k in range(-6, 7):
            g.line([(hx + k * 58 - 220, hy - 220), (hx + k * 58 + 220, hy + 220)], fill=120, width=9)
            g.line([(hx + k * 58 + 220, hy - 220), (hx + k * 58 - 220, hy + 220)], fill=120, width=9)
        grille = ImageChops.multiply(grille, head)
    shine = shape(lambda d: d.ellipse((hx - r * 0.62, hy - r * 0.72, hx + r * 0.05, hy - r * 0.1), fill=170)).filter(ImageFilter.GaussianBlur(26))
    rot = lambda m: m.rotate(-24, resample=Image.BICUBIC, center=(cx, 480))
    head, neck, body, grille, shine = map(rot, (head, neck, body, grille, shine))
    whole = ImageChops.lighter(ImageChops.lighter(head, neck), body)
    outline = whole.filter(ImageFilter.MaxFilter(25 if small else 13))
    shadow = ImageChops.offset(whole, 14, 26).filter(ImageFilter.GaussianBlur(24))
    paint(img, ImageChops.multiply(shadow.point(lambda v: v * 0.6), tile), (0, 0, 10))
    paint(img, ImageChops.multiply(outline, tile), (18, 20, 40))
    paint(img, ImageChops.multiply(body, tile), vgrad(S, (120, 128, 160), (52, 56, 84)))
    paint(img, ImageChops.multiply(head, tile), vgrad(S, (250, 251, 255), (150, 158, 190)))
    paint(img, ImageChops.multiply(grille, tile), (92, 98, 130))
    paint(img, ImageChops.multiply(shine, tile), (255, 255, 255))
    paint(img, ImageChops.multiply(neck, tile), (255, 176, 214))
    return img


def main():
    args = [a for a in sys.argv[1:]]
    sheet = None
    if "--sheet" in args:
        i = args.index("--sheet"); sheet = Path(args[i + 1]); del args[i:i + 2]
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
