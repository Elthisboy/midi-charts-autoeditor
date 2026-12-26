"""
Highway sprites built from YARG's own gameplay textures (github.com/YARC-Official/YARG, LGPL-3.0-or-later,
© YARC contributors), on top of the bodies make_highway_assets.py renders.

YARG's textures are greyscale and get the lane colour in its shaders; here each one is coloured the same
way (dark stays dark, the mid-greys take the colour, the highlights stay white), put in perspective
(the top face squashed like a gem seen from the camera) and laid on the side band / socket of our own
sprite, so the layout contract of YargLaneControl does not change (see make_highway_assets.py).

    python make_yarg_sprites.py <folder with the YARG textures> [out_dir]

The folder is what tools/bench downloaded: Notes_Circular_NormalNote.png, …_NormalNoteInverted.png,
…_StarpowerNote.png, Notes_Rectangular_NormalNote.png, …_CymbalNote.png, Frets_CircularFret.png,
Particles_FretHit_Big.png, Particles_FretHit_Ring.png and LICENSE-YARG.txt (copied next to the sprites).
"""
from __future__ import annotations

import shutil
import sys
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import make_highway_assets as MH  # noqa: E402

W, H = MH.W, MH.H
CX, CY, R, FLAT = MH.CX, MH.CY, MH.R, MH.FLAT


def tint(gray_rgba: Image.Image, color, colour_amount=1.0) -> Image.Image:
    """YARG-style colouring of a greyscale texture: black stays black, mid-greys take the colour,
    the brightest parts go to white."""
    a = np.asarray(gray_rgba.convert("RGBA")).astype(np.float32) / 255
    g = a[..., :3].mean(2)
    c = np.array(color, np.float32) / 255
    col = c[None, None, :] * np.clip(g * 1.55, 0, 1)[..., None]
    white = np.clip((g - 0.62) / 0.38, 0, 1)[..., None] ** 1.4
    out = col * (1 - white) + white
    out = g[..., None] * (1 - colour_amount) + out * colour_amount
    rgba = np.dstack([np.clip(out, 0, 1), a[..., 3]])
    return Image.fromarray((rgba * 255).astype(np.uint8), "RGBA")


def crop(path: Path, box=None, largest=False) -> Image.Image:
    """A piece of a texture atlas; largest = keep only the biggest connected shape inside the box (the
    atlas packs other pieces of the mesh next to it)."""
    im = Image.open(path).convert("RGBA")
    im = im.crop(box) if box else im
    if largest:
        from scipy import ndimage
        a = np.asarray(im).copy()
        lab, n = ndimage.label(a[..., 3] > 20)
        if n > 1:
            keep = 1 + int(np.argmax(ndimage.sum(np.ones_like(lab), lab, range(1, n + 1))))
            a[..., 3] = np.where(lab == keep, a[..., 3], 0)
            im = Image.fromarray(a, "RGBA")
    return im


def our_body(fn, *args) -> Image.Image:
    """Our own sprite (side band, shadow, socket) at the final size."""
    rgb, a = fn(*args)[:2]
    img = np.dstack([rgb, np.clip(a, 0, 1) * 255]).astype(np.uint8)
    return Image.fromarray(img, "RGBA").resize((W, H), Image.LANCZOS)


def place(base: Image.Image, top: Image.Image, cx, cy, hw, hh) -> Image.Image:
    t = top.resize((int(round(hw * 2)), int(round(hh * 2))), Image.LANCZOS)
    out = base.copy()
    out.alpha_composite(t, (int(round(cx - hw)), int(round(cy - hh))))
    return out


def main():
    src = Path(sys.argv[1])
    out = Path(sys.argv[2]) if len(sys.argv) > 2 else Path(__file__).resolve().parents[2] / "MidiLyricEditor" / "Assets" / "Highway"
    out.mkdir(parents=True, exist_ok=True)
    note = crop(src / "Notes_Circular_NormalNote.png", (4, 2, 1022, 1020))
    hopo = crop(src / "Notes_Circular_NormalNoteInverted.png")
    star = crop(src / "Notes_Circular_StarpowerNote.png", (31, 8, 991, 921), largest=True)
    cym = crop(src / "Notes_Rectangular_CymbalNote.png", (9, 9, 1015, 1015))
    ring = crop(src / "Frets_CircularFret.png", (13, 394, 631, 1012))
    well = crop(src / "Frets_CircularFret.png", (703, 722, 951, 970))
    n = 0
    for name, col in MH.COLORS.items():
        body = our_body(MH.gem, col)
        top = star if name == "sp" else note
        place(body, tint(top, col), CX, CY, R, R * FLAT).save(out / f"gem_{name}.png")
        place(body, tint(star if name == "sp" else hopo, col), CX, CY, R, R * FLAT).save(out / f"gem_{name}_hopo.png")
        our_body(MH.pad, col).save(out / f"pad_{name}.png")      # YARG's pad face sits on an opaque atlas: ours
        cymbal = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        shadow = our_body(MH.cymbal, col)                       # our disc underneath gives the shadow
        cymbal.alpha_composite(shadow)
        place(cymbal, tint(cym, col, 0.45), CX, CY, 186, 93).save(out / f"cymbal_{name}.png")
        for lit in (False, True):
            base = our_body(MH.fret, col, lit)
            f = place(base, tint(well, col, 0.25 if not lit else 0.9), CX, 144, 172 * 0.66, 172 * MH.FLAT * 0.66)
            f = place(f, tint(ring, col), CX, 144, 172, 172 * MH.FLAT)
            f.save(out / f"fret_{name}{'_lit' if lit else ''}.png")
        n += 7
    # flat faces for the 3D highway (Highway3DControl puts them on the top of its meshes)
    for name, col in MH.COLORS.items():
        S = 512
        def opaque(im, bg=(18, 20, 30)):
            base = Image.new("RGBA", (S, S), bg + (255,))
            base.alpha_composite(im.resize((S, S), Image.LANCZOS))
            return base.convert("RGB")
        if name == "sp":
            face = tint(note, col)
            face.alpha_composite(tint(star, (235, 250, 255)).resize(face.size, Image.LANCZOS))
            opaque(face).save(out / "top_gem_sp.png")
            opaque(face).save(out / "top_hopo_sp.png")
        else:
            opaque(tint(note, col)).save(out / f"top_gem_{name}.png")
            opaque(tint(hopo, col)).save(out / f"top_hopo_{name}.png")
        opaque(tint(cym, col, 0.45), (120, 124, 140)).save(out / f"top_cymbal_{name}.png")
        fr = Image.new("RGBA", ring.size, (0, 0, 0, 0))
        fr.alpha_composite(tint(well, col, 0.3).resize((int(ring.size[0] * 0.66), int(ring.size[1] * 0.66))),
                           (int(ring.size[0] * 0.17), int(ring.size[1] * 0.17)))
        fr.alpha_composite(tint(ring, col))
        opaque(fr, (40, 44, 58)).save(out / f"top_fret_{name}.png")
    flash = Image.open(src / "Particles_FretHit_Big.png").convert("RGBA").resize((256, 256), Image.LANCZOS)
    flash.save(out / "flash.png")
    shutil.copyfile(src / "LICENSE-YARG.txt", out / "LICENSE-YARG.txt")
    (out / "CREDITS.txt").write_text(
        "Gem, pad, cymbal and fret faces and the hit flash are built from YARG's gameplay textures\n"
        "(https://github.com/YARC-Official/YARG, Assets/Art/Textures/Gameplay), (c) YARC contributors,\n"
        "licensed under the GNU Lesser General Public License v3.0 or later (LICENSE-YARG.txt).\n"
        "They were coloured per lane and put in perspective by tools/assets/make_yarg_sprites.py.\n"
        "Bodies, shadows, sockets and the kick bar: tools/assets/make_highway_assets.py.\n", encoding="utf-8")
    print(f"{n + 1} sprites con texturas de YARG en {out}")


if __name__ == "__main__":
    main()
