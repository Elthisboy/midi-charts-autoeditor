"""
Highway sprites for the instrument editor (MidiLyricEditor/Assets/Highway/*.png), in the spirit of
Guitar Hero / Rock Band gems but our own drawings: every sprite is rendered here from a height map and
lit (Blinn-Phong with a rim light), supersampled 3× and reduced for clean edges.

    python make_highway_assets.py [out_dir]

Sprites (transparent PNG):
    gem_<c>.png / gem_<c>_hopo.png        five-fret gems: a plastic puck with a coloured body, a white rim,
                                          a dark well and a coloured core (HOPO: no well, a bright cap)
    pad_<c>.png                           drum pad (snare / tom): a glossy rounded bar
    cymbal_<c>.png                        cymbal: a brushed metal disc with grooves and a coloured bell
    kick_<c>.png                          kick: a long glossy bar with white end caps (drawn stretched)
    fret_<c>.png / fret_<c>_lit.png       strikeline keys: a ring on a dark socket, unlit and pressed / lit
    flash.png                             hit flash
<c> = green red yellow blue orange purple sp (star power, cyan).

Layout contract with YargLaneControl: gems and pads are 384×288 with the top face centred at (192, 120)
and a top-face half-width of 170 px (half-height 170 × 0.58); fret keys 384×288 centred at (192, 144).
"""
from __future__ import annotations

import sys
from pathlib import Path

import numpy as np
from PIL import Image

SS = 3                                    # supersampling
COLORS = {
    "green": (60, 205, 95), "red": (235, 70, 80), "yellow": (245, 205, 50), "blue": (60, 130, 245),
    "orange": (245, 140, 50), "purple": (170, 90, 235), "sp": (120, 230, 255),
}
W, H = 384, 288
CX, CY, R, FLAT = 192, 120, 170, 0.58     # top face of a gem


def grid(w=W, h=H):
    y, x = np.mgrid[0:h * SS, 0:w * SS].astype(np.float32) / SS
    return x, y


def smooth(e0, e1, x):
    t = np.clip((x - e0) / (e1 - e0 + 1e-9), 0, 1)
    return t * t * (3 - 2 * t)


def light(hmap, base, spec=0.9, shin=40.0, amb=0.35, rim=0.25, scale=1.0):
    """Shade an RGB base by the normals of a height map (light from upper left, slightly front)."""
    gy, gx = np.gradient(hmap * scale)
    n = np.dstack([-gx, -gy, np.ones_like(hmap)])
    n /= np.linalg.norm(n, axis=2, keepdims=True)
    L = np.array([-0.45, -0.65, 0.62]); L /= np.linalg.norm(L)
    V = np.array([0, -0.35, 0.94]); V /= np.linalg.norm(V)
    Hh = (L + V); Hh /= np.linalg.norm(Hh)
    diff = np.clip((n * L).sum(2), 0, 1)
    sp = np.clip((n * Hh).sum(2), 0, 1) ** shin
    fres = (1 - np.clip(n[..., 2], 0, 1)) ** 2
    col = base * (amb + (1 - amb) * diff)[..., None] + (spec * sp + rim * fres)[..., None] * 255
    return np.clip(col, 0, 255)


def save(rgb, alpha, path: Path, w=W, h=H):
    img = np.dstack([rgb, np.clip(alpha, 0, 1) * 255]).astype(np.uint8)
    im = Image.fromarray(img, "RGBA").resize((w, h), Image.LANCZOS)
    im.save(path)


def mix(a, b, t):
    t = np.asarray(t)[..., None] if np.ndim(t) else t
    return np.asarray(a, np.float32) * (1 - t) + np.asarray(b, np.float32) * t


# ── five-fret gem ─────────────────────────────────────────────────────────

def gem(color, hopo=False):
    x, y = grid()
    c = np.array(color, np.float32)
    side = 34.0                                            # puck thickness (screen px)
    # top face in "unsquashed" radius
    rt = np.hypot((x - CX) / R, (y - CY) / (R * FLAT))
    # side band: the ellipse swept down by `side`
    yy = np.clip(y - CY, 0, side)
    rs = np.hypot((x - CX) / R, (y - CY - yy) / (R * FLAT))
    in_top = rt <= 1.0
    in_side = (rs <= 1.0) & (y >= CY) & ~in_top
    # shadow under the puck
    rsh = np.hypot((x - CX) / (R * 1.04), (y - CY - side - 6) / (R * FLAT * 0.95))
    shadow = np.clip(1 - rsh, 0, 1) ** 0.6 * 0.55

    # height profile of the top face (radius 0 centre … 1 edge)
    r = rt
    h = np.zeros_like(r)
    h += smooth(1.0, 0.93, r) * 0.6                        # outer bevel up
    h += smooth(0.93, 0.86, r) * 0.25                      # white rim lip
    if not hopo:
        h -= smooth(0.62, 0.52, r) * 0.55                  # dark well
        h += smooth(0.30, 0.20, r) * 0.35                  # coloured core dome
    else:
        h += smooth(0.62, 0.40, r) * 0.45                  # bright domed cap
    base = np.zeros(r.shape + (3,), np.float32)
    body = mix(c * 0.55, c, smooth(1.0, 0.9, r))
    base[:] = body
    rim = (r > 0.80) & (r < 0.93)
    base[rim] = mix(base[rim], (240, 242, 248), 0.9)
    if not hopo:
        well = r < 0.55
        base[well] = mix(c * 0.18 + 12, (22, 24, 34), 0.6)
        core = r < 0.26
        base[core] = mix(c, (255, 255, 255), 0.25)
    else:
        cap = r < 0.62
        base[cap] = mix(c, (255, 255, 255), np.clip(0.55 - r[cap] * 0.6, 0, 0.55))
    top = light(h * 60, base, spec=1.0, shin=55, amb=0.42)
    # side band: darker body with a vertical gradient and a white stripe
    t = np.clip((y - CY) / side, 0, 1)
    sidec = mix(c * 0.7, c * 0.32, t)
    stripe = (t > 0.25) & (t < 0.42)
    sidec[stripe] = mix(sidec[stripe], (210, 214, 225), 0.55)

    rgb = np.zeros(x.shape + (3,), np.float32)
    a = np.zeros(x.shape, np.float32)
    rgb[:] = 0
    a = np.maximum(a, shadow)
    rgb[in_side] = sidec[in_side]
    a[in_side] = 1
    rgb[in_top] = top[in_top]
    a[in_top] = 1
    # edge anti-alias is done by the down-sampling
    return rgb, a


# ── drum pad (snare / tom) ────────────────────────────────────────────────

def rounded_box_sdf(x, y, cx, cy, hw, hh, rad):
    qx = np.abs(x - cx) - (hw - rad)
    qy = np.abs(y - cy) - (hh - rad)
    return np.hypot(np.maximum(qx, 0), np.maximum(qy, 0)) + np.minimum(np.maximum(qx, qy), 0) - rad


def pad(color):
    x, y = grid()
    c = np.array(color, np.float32)
    hw, hh, side = 178, 56, 26
    d_top = rounded_box_sdf(x, y, CX, CY, hw, hh, hh * 0.95)
    d_side = rounded_box_sdf(x, y, CX, CY + side / 2, hw, hh + side / 2, hh * 0.95)
    d_sh = rounded_box_sdf(x, y, CX, CY + side + 10, hw * 1.02, hh, hh)
    shadow = np.clip(-d_sh / 30, 0, 1) * 0.5
    inside = -d_top
    h = smooth(0, 14, inside) * 0.8 + smooth(14, 40, inside) * 0.2
    base = mix(c * 0.6, c, smooth(0, 20, inside))
    gloss = (y < CY - hh * 0.15) & (inside > 10)
    base[gloss] = mix(base[gloss], (255, 255, 255), 0.18)
    top = light(h * 50, base, spec=0.9, shin=60, amb=0.45)
    t = np.clip((y - CY) / (hh + side), 0, 1)
    sidec = mix(c * 0.55, c * 0.25, t)
    rgb = np.zeros(x.shape + (3,), np.float32)
    a = shadow.copy()
    ins = d_side <= 0
    rgb[ins] = sidec[ins]; a[ins] = 1
    it = d_top <= 0
    rgb[it] = top[it]; a[it] = 1
    return rgb, a


# ── cymbal ────────────────────────────────────────────────────────────────

def cymbal(color):
    x, y = grid()
    c = np.array(color, np.float32)
    Rc = 186
    r = np.hypot((x - CX) / Rc, (y - CY) / (Rc * 0.5))
    ang = np.arctan2((y - CY) / 0.5, x - CX)
    inside = r <= 1
    rsh = np.hypot((x - CX) / (Rc * 1.02), (y - CY - 22) / (Rc * 0.5))
    shadow = np.clip(1 - rsh, 0, 1) ** 0.6 * 0.5
    # a shallow cone with lathe grooves and a raised bell
    h = (1 - r) * 0.35 + 0.012 * np.sin(r * 120) + smooth(0.30, 0.18, r) * 0.5
    metal = np.full(r.shape + (3,), 205, np.float32)
    metal *= (0.82 + 0.18 * np.cos(ang * 2 + 0.6))[..., None]            # brushed anisotropic sheen
    metal = mix(metal, (240, 244, 252), smooth(0.95, 1.0, r) * 0.6)
    bell = r < 0.34
    metal[bell] = mix(c, (255, 255, 255), np.clip(0.4 - r[bell], 0, 0.4))
    ring = (r > 0.34) & (r < 0.40)
    metal[ring] = c * 0.6
    top = light(h * 70, metal, spec=1.1, shin=70, amb=0.5, rim=0.2)
    edge = (r > 0.97) & inside
    top[edge] = top[edge] * 0.8
    rgb = np.zeros(x.shape + (3,), np.float32)
    a = shadow.copy()
    rgb[inside] = top[inside]; a[inside] = 1
    return rgb, a


# ── kick bar ──────────────────────────────────────────────────────────────

def kick(color, w=768, h=96):
    y, x = np.mgrid[0:h * SS, 0:w * SS].astype(np.float32) / SS
    c = np.array(color, np.float32)
    cy, hh = 40, 24
    d = rounded_box_sdf(x, y, w / 2, cy, w / 2 - 8, hh, hh)
    ds = rounded_box_sdf(x, y, w / 2, cy + 12, w / 2 - 8, hh + 6, hh)
    dsh = rounded_box_sdf(x, y, w / 2, cy + 30, w / 2 - 4, hh, hh)
    shadow = np.clip(-dsh / 20, 0, 1) * 0.5
    inside = -d
    hmap = smooth(0, 12, inside)
    base = mix(c * 0.6, c, smooth(0, 14, inside))
    caps = (x < 70) | (x > w - 70)
    base[caps] = mix(base[caps], (245, 246, 250), 0.92)
    top = light(hmap * 40, base, spec=0.9, shin=60, amb=0.45)
    sidec = np.zeros_like(top); sidec[:] = c * 0.35
    sidec[caps] = (150, 154, 165)
    rgb = np.zeros(x.shape + (3,), np.float32)
    a = shadow.copy()
    i2 = ds <= 0
    rgb[i2] = sidec[i2]; a[i2] = 1
    it = d <= 0
    rgb[it] = top[it]; a[it] = 1
    return rgb, a, w, h


# ── strikeline key ────────────────────────────────────────────────────────

def fret(color, lit=False):
    x, y = grid()
    c = np.array(color, np.float32)
    cy = 144
    r = np.hypot((x - CX) / 172, (y - cy) / (172 * FLAT))
    inside = r <= 1
    h = smooth(1.0, 0.9, r) * 0.7 - smooth(0.74, 0.66, r) * 0.6 + smooth(0.45, 0.2, r) * (0.5 if lit else 0.15)
    base = np.zeros(r.shape + (3,), np.float32)
    base[:] = (60, 64, 80)                                                    # chrome socket
    ring = (r > 0.66) & (r < 0.9)
    base[ring] = c if lit else c * 0.85
    inner = r <= 0.66
    if lit:
        base[inner] = mix(mix(c, (255, 255, 255), 0.75), c, np.clip(r[inner] / 0.66, 0, 1) ** 2)
    else:
        base[inner] = mix((20, 22, 32), c * 0.25, np.clip(1 - r[inner] / 0.66, 0, 1) * 0.6)
    top = light(h * 55, base, spec=0.8, shin=45, amb=0.5)
    rgb = np.zeros(x.shape + (3,), np.float32)
    a = np.zeros(x.shape, np.float32)
    if lit:
        rg = np.hypot((x - CX) / 192, (y - cy) / 140)
        glow = np.clip(1 - rg, 0, 1) ** 1.6
        rgb[:] = mix(c, (255, 255, 255), 0.3)
        a = glow * 0.85
    rgb[inside] = top[inside]; a[inside] = 1
    return rgb, a


def flash():
    x, y = grid(256, 256)
    r = np.hypot(x - 128, y - 128) / 128
    ang = np.arctan2(y - 128, x - 128)
    rays = (0.5 + 0.5 * np.cos(ang * 10)) ** 6
    a = np.clip(1 - r, 0, 1) ** 2 * (0.55 + 0.45 * rays)
    rgb = np.zeros(x.shape + (3,), np.float32); rgb[:] = (255, 250, 230)
    return rgb, a


def main():
    out = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parents[2] / "MidiLyricEditor" / "Assets" / "Highway"
    out.mkdir(parents=True, exist_ok=True)
    for name, col in COLORS.items():
        save(*gem(col), out / f"gem_{name}.png")
        save(*gem(col, hopo=True), out / f"gem_{name}_hopo.png")
        save(*pad(col), out / f"pad_{name}.png")
        save(*cymbal(col), out / f"cymbal_{name}.png")
        rgb, a, w, h = kick(col)
        save(rgb, a, out / f"kick_{name}.png", w, h)
        save(*fret(col), out / f"fret_{name}.png")
        save(*fret(col, True), out / f"fret_{name}_lit.png")
    save(*flash(), out / "flash.png", 256, 256)
    print(f"{len(list(out.glob('*.png')))} sprites en {out}")


if __name__ == "__main__":
    main()
