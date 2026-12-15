"""Generates packaging/image.png, the Steam Workshop cover for this mod.

Run from anywhere:  python packaging/make-image.py

Design: "纸上开黑" (paper lobby) — a warm cream / dark-ink / coral editorial poster:
oversized CJK display type, a coral marker block with ink lettering, a fan of three room
cards on a yellow disc, and a dark-green ticket footer. The artwork deliberately carries no
version numbers (mod, game or host): versions age badly and belong in the Workshop
description, not in the art. The only digit displayed is the 2 in the game name.

Pillow only: every shape is drawn here, with no external or generated art asset. Output is
deterministic (no randomness, no timestamps) and is drawn on a 4x canvas before one LANCZOS
downsample. The 512px cover targets the ~120px preview Steam shows in a Workshop list.

Fonts: Noto Sans SC VF (Black / Bold weights) and Rubik Bold from C:/Windows/Fonts. The
fixed layout was measured against those local font files; a missing font stops with a clear
message rather than silently changing the composition.
"""

from __future__ import annotations

import hashlib
import math
import sys
from functools import lru_cache
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont

PREVIEW = 512
SCALE = 4
SIZE = PREVIEW * SCALE
TARGET = Path(__file__).resolve().parent / "image.png"
FONT_DIR = Path("C:/Windows/Fonts")
CN_FONT = FONT_DIR / "NotoSansSC-VF.ttf"
LATIN_FONT = FONT_DIR / "Rubik-Bold.ttf"
USED_FONTS: set[str] = set()


def sc(v: float) -> int:
    """1x layout value -> 4x canvas pixel coordinate."""
    return int(round(v * SCALE))


def scb(x: float, y: float) -> tuple[int, int]:
    return (sc(x), sc(y))


def clamp(v, low=0, high=255):
    return max(low, min(high, int(round(v))))


def blend(c1, c2, t):
    return tuple(clamp(a + (b - a) * t) for a, b in zip(c1, c2))


@lru_cache(maxsize=256)
def font(kind: str, size: float, weight: str = "Bold"):
    """Font sizes are in 1x pixels; returns a 4x canvas face."""
    px_size = max(1, sc(size))
    if kind == "cn":
        try:
            face = ImageFont.truetype(str(CN_FONT), px_size)
            face.set_variation_by_name(weight)
        except (OSError, ValueError) as exc:
            raise SystemExit(
                f"Cannot load the required Chinese font {CN_FONT} (weight {weight!r}): {exc}. "
                "Install Noto Sans SC VF, or update CN_FONT in make-image.py."
            )
        USED_FONTS.add(CN_FONT.name)
        return face
    if kind == "rubik":
        try:
            face = ImageFont.truetype(str(LATIN_FONT), px_size)
        except OSError as exc:
            raise SystemExit(
                f"Cannot load the required Latin font {LATIN_FONT}: {exc}. "
                "Install Rubik Bold, or update LATIN_FONT in make-image.py."
            )
        USED_FONTS.add(LATIN_FONT.name)
        return face
    raise KeyError(kind)


def ink_bbox(text: str, face, stroke: int = 0):
    probe = ImageDraw.Draw(Image.new("L", (1, 1)))
    return probe.textbbox((0, 0), text, font=face, stroke_width=sc(stroke) if stroke else 0)


def ink_size(text: str, face, stroke: int = 0):
    b = ink_bbox(text, face, stroke)
    return b[2] - b[0], b[3] - b[1]


def draw_ink(draw: ImageDraw.ImageDraw, x: float, top: float, text: str, face, fill,
             align: str = "left"):
    """Draw text with its true ink box starting at (x, top), all in 1x units."""
    b = ink_bbox(text, face)
    w, h = b[2] - b[0], b[3] - b[1]
    xp = sc(x)
    if align == "center":
        xp -= w / 2
    elif align == "right":
        xp -= w
    yp = sc(top)
    draw.text((xp - b[0], yp - b[1]), text, font=face, fill=fill)
    return (xp / SCALE, yp / SCALE, (xp + w) / SCALE, (yp + h) / SCALE)


def tracked_width(text: str, face, spacing: float):
    d = ImageDraw.Draw(Image.new("L", (1, 1)))
    return sum(d.textlength(ch, font=face) for ch in text) + sc(spacing) * (len(text) - 1)


def draw_tracked(draw, x: float, top: float, text: str, face, fill, spacing: float,
                 align: str = "left"):
    """Letter-spaced text aligned by its ink top; x may be a left, centre or right edge."""
    b = ink_bbox(text, face)
    total = tracked_width(text, face, spacing)
    if align == "center":
        pen = sc(x) - total / 2
    elif align == "right":
        pen = sc(x) - total
    else:
        pen = sc(x) - b[0]
    d0 = ImageDraw.Draw(Image.new("L", (1, 1)))
    baseline = sc(top) - b[1]
    for ch in text:
        draw.text((pen, baseline), ch, font=face, fill=fill, anchor="ls")
        pen += d0.textlength(ch, font=face) + sc(spacing)
    return total / SCALE


def make_vertical_gradient(w: int, h: int, stops):
    """Vertical RGB gradient from [(0..1, (r,g,b)), ...] stops."""
    strip = Image.new("RGB", (1, h))
    load = strip.load()
    for y in range(h):
        t = y / max(1, h - 1)
        a, b = stops[0], stops[-1]
        for i in range(len(stops) - 1):
            if stops[i][0] <= t <= stops[i + 1][0]:
                a, b = stops[i], stops[i + 1]
                break
        local_t = 0.0 if b[0] == a[0] else (t - a[0]) / (b[0] - a[0])
        load[0, y] = blend(a[1], b[1], local_t)
    return strip.resize((w, h), Image.Resampling.BILINEAR)


def color_layer(size, color, mask):
    layer = Image.new("RGBA", size, tuple(color[:3]) + (255,))
    layer.putalpha(mask)
    return layer


def add_glow(img: Image.Image, cx: float, cy: float, rx: float, ry: float,
             color, strength: float, blur: float):
    """Soft elliptical light, computed at 1x and scaled up."""
    mask = Image.new("L", (PREVIEW, PREVIEW), 0)
    ImageDraw.Draw(mask).ellipse((cx - rx, cy - ry, cx + rx, cy + ry), fill=int(255 * strength))
    mask = mask.filter(ImageFilter.GaussianBlur(blur))
    layer = Image.new("RGBA", (PREVIEW, PREVIEW), tuple(color[:3]) + (0,))
    layer.putalpha(mask)
    img.alpha_composite(layer.resize(img.size, Image.Resampling.BICUBIC))


def add_mask_layer(img: Image.Image, mask: Image.Image, color, strength: float = 1.0):
    m = mask.point(lambda v: int(v * strength))
    img.alpha_composite(color_layer(img.size, color, m))


def add_rotated(img: Image.Image, local: Image.Image, center: tuple[float, float], angle: float):
    """Rotate a hi-res local object around its centre and alpha-composite it."""
    rotated = local.rotate(angle, resample=Image.Resampling.BICUBIC, expand=True)
    cx, cy = sc(center[0]), sc(center[1])
    layer = Image.new("RGBA", img.size, (0, 0, 0, 0))
    layer.paste(rotated, (int(round(cx - rotated.width / 2)), int(round(cy - rotated.height / 2))))
    img.alpha_composite(layer)


def text_alpha_mask(x: float, top: float, text: str, face, align: str = "left"):
    mask = Image.new("L", (SIZE, SIZE), 0)
    draw_ink(ImageDraw.Draw(mask), x, top, text, face, 255, align=align)
    return mask


def ellipse_bbox(cx: float, cy: float, rx: float, ry: float | None = None):
    if ry is None:
        ry = rx
    return (sc(cx - rx), sc(cy - ry), sc(cx + rx), sc(cy + ry))


# ---------------------------------------------------------------------------
# Original vector art: room cards, badge, icons and the composition itself.
# ---------------------------------------------------------------------------


def _star4(draw, cx, cy, r_out, r_in, fill, rotation=-90):
    pts = []
    for i in range(8):
        r = r_out if i % 2 == 0 else r_in
        a = math.radians(rotation + i * 45)
        pts.append((sc(cx + math.cos(a) * r), sc(cy + math.sin(a) * r)))
    draw.polygon(pts, fill=fill)


def _mini_room_card(fill, accent, ring_fill, variant=0):
    """A 4x local 'lobby room card' for the editorial direction."""
    w, h = sc(76), sc(102)
    local = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(local)
    ink = (19, 58, 52, 255)
    # hard offset ink shadow
    d.rounded_rectangle((sc(2), sc(3), w - sc(2), h - sc(1)), radius=sc(13), fill=(19, 58, 52, 255))
    d.rounded_rectangle((sc(1), sc(1), w - sc(8), h - sc(8)), radius=sc(12), fill=tuple(fill) + (255,),
                        outline=ink, width=sc(2.6))
    # little cream inset frame + top row
    d.rounded_rectangle((sc(8), sc(8), w - sc(15), h - sc(15)), radius=sc(8), outline=tuple(ring_fill) + (170,), width=sc(1.0))
    d.ellipse((sc(14), sc(15), sc(25), sc(26)), fill=tuple(ring_fill) + (255,), outline=ink, width=sc(1.5))
    d.rounded_rectangle((sc(31), sc(17), sc(50), sc(21)), radius=sc(2), fill=ink)
    d.rounded_rectangle((sc(31), sc(24), sc(42), sc(27)), radius=sc(1.5), fill=tuple(ring_fill) + (170,))
    # main glyph: three seats in a loose triangle or a room arch
    if variant == 0:
        # white doorway with warm sun inside
        d.rounded_rectangle((sc(25), sc(38), sc(48), sc(70)), radius=sc(10), fill=tuple(ring_fill) + (255,), outline=ink, width=sc(1.8))
        d.rectangle((sc(25), sc(57), sc(48), sc(70)), fill=tuple(ring_fill) + (255,))
        d.rectangle((sc(39), sc(57), sc(48), sc(70)), fill=ink)
        d.ellipse((sc(38.2), sc(59), sc(41.8), sc(62.6)), fill=tuple(ring_fill) + (255,))
    elif variant == 1:
        for ox, oy, rr in [(-13, -1, 6.5), (10, -1, 6.5), (-2, 10, 6.5)]:
            d.ellipse((sc(37 + ox - rr), sc(52 + oy - rr), sc(37 + ox + rr), sc(52 + oy + rr)),
                      fill=tuple(accent) + (255,), outline=ink, width=sc(1.6))
        d.rounded_rectangle((sc(19), sc(68), sc(59), sc(72)), radius=sc(2), fill=ink)
    else:
        # bold invite bubble
        d.rounded_rectangle((sc(15), sc(40), sc(58), sc(64)), radius=sc(10), fill=(255, 245, 222, 255), outline=ink, width=sc(1.8))
        d.polygon([(sc(24), sc(63)), (sc(23), sc(74)), (sc(36), sc(63))], fill=(255, 245, 222, 255), outline=ink)
        d.line((sc(24), sc(62), sc(23), sc(73)), fill=(255, 245, 222, 255), width=sc(2))
        d.line((sc(30), sc(52), sc(44), sc(52)), fill=ink, width=sc(2))
        d.line((sc(30), sc(58), sc(38), sc(58)), fill=(240, 86, 44, 255), width=sc(1.7))
    # bottom small status lines
    d.rounded_rectangle((sc(15), sc(79), sc(46), sc(83)), radius=sc(2), fill=ink)
    d.rounded_rectangle((sc(49), sc(79), sc(57), sc(83)), radius=sc(2), fill=tuple(accent) + (255,))
    # round clip
    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle((sc(1), sc(1), w - sc(8), h - sc(8)), radius=sc(12), fill=255)
    local.putalpha(mask)
    return local


def _b_badge(img, x, y, w, h, text, angle=-2.0):
    f = font("cn", 19, "Bold")
    bw, bh = sc(w), sc(h)
    local = Image.new("RGBA", (bw + sc(14), bh + sc(14)), (0, 0, 0, 0))
    d = ImageDraw.Draw(local)
    pad = sc(7)
    ink = (19, 58, 52, 255)
    d.rounded_rectangle((pad + sc(2), pad + sc(4), pad + bw + sc(2), pad + bh + sc(4)), radius=sc(h / 2), fill=(19, 58, 52, 180))
    d.rounded_rectangle((pad, pad, pad + bw, pad + bh), radius=sc(h / 2), fill=(247, 198, 70, 255), outline=ink, width=sc(2.2))
    # phone icon
    d.rounded_rectangle((pad + sc(13), pad + sc(10.5), pad + sc(25), pad + sc(34.5)), radius=sc(4),
                        outline=ink, width=sc(2.0))
    d.line((pad + sc(17), pad + sc(29), pad + sc(21), pad + sc(29)), fill=ink, width=sc(1.3))
    d.text((pad + sc(33), pad + bh / 2 - sc(0.2)), text, font=f, fill=ink, anchor="lm")
    # shadow
    shadow = Image.new("L", img.size, 0)
    probe = Image.new("L", (bw + sc(14), bh + sc(14)), 0)
    probe.paste(local.getchannel("A"), (sc(3), sc(5)))
    probe = probe.filter(ImageFilter.GaussianBlur(sc(2.0)))
    shadow.paste(probe, (sc(x - 7), sc(y - 7)))
    add_mask_layer(img, shadow, (24, 52, 44), 0.28)
    add_rotated(img, local, (x + w / 2, y + h / 2), angle)


def _b_icon_block(img, cx, cy, kind, colour=(248, 205, 94, 255), ink=(19, 58, 52, 255)):
    layer = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    if kind == "grid":
        s, gap = 10.5, 3.4
        for ox, oy in [(-s - gap / 2, -s - gap / 2), (gap / 2, -s - gap / 2),
                       (-s - gap / 2, gap / 2), (gap / 2, gap / 2)]:
            d.rounded_rectangle((sc(cx + ox), sc(cy + oy), sc(cx + ox + s), sc(cy + oy + s)),
                                radius=sc(2.4), outline=colour, width=sc(2.2))
    elif kind == "filter":
        pts = [(cx - 11, cy - 9), (cx + 11, cy - 9), (cx + 3, cy + 1), (cx + 3, cy + 11),
               (cx - 3, cy + 7), (cx - 3, cy + 1)]
        d.polygon([scb(*p) for p in pts], fill=colour)
        # little coral notch to add colour
        d.ellipse((sc(cx + 6), sc(cy - 12), sc(cx + 12), sc(cy - 6)), fill=(240, 86, 44, 255))
    elif kind == "ticket":
        d.rounded_rectangle((sc(cx - 12), sc(cy - 8), sc(cx + 12), sc(cy + 8)), radius=sc(4),
                            fill=colour)
        d.rectangle((sc(cx - 2), sc(cy - 8), sc(cx - 1), sc(cy + 8)), fill=(19, 58, 52, 255))
        d.line((sc(cx + 3), sc(cy), sc(cx + 8), sc(cy)), fill=(19, 58, 52, 255), width=sc(2))
        d.line((sc(cx + 6), sc(cy - 2), sc(cx + 8), sc(cy)), fill=(19, 58, 52, 255), width=sc(2))
        d.line((sc(cx + 6), sc(cy + 2), sc(cx + 8), sc(cy)), fill=(19, 58, 52, 255), width=sc(2))
    elif kind == "replay":
        d.arc(ellipse_bbox(cx, cy, 11, 11), 42, 310, fill=colour, width=sc(2.5))
        d.polygon([(sc(cx + 10), sc(cy - 9.5)), (sc(cx + 5.2), sc(cy - 7.0)), (sc(cx + 10.6), sc(cy - 3.4))], fill=colour)
        d.polygon([(sc(cx - 3.8), sc(cy - 5.4)), (sc(cx - 3.8), sc(cy + 5.4)), (sc(cx + 5.2), sc(cy))],
                  fill=(248, 239, 218, 255))
    img.alpha_composite(layer)


def build():
    ink = (19, 58, 52)
    coral = (240, 87, 45)
    paper_top = (249, 241, 226)
    paper_bottom = (237, 222, 196)
    gold = (247, 198, 70)

    img = Image.new("RGBA", (SIZE, SIZE), paper_top + (255,))
    img.alpha_composite(make_vertical_gradient(SIZE, SIZE, [
        (0.0, paper_top), (0.55, (246, 235, 215)), (1.0, paper_bottom)
    ]).convert("RGBA"))

    # soft warm sun patches in the paper (keeps the large flat colour alive)
    add_glow(img, 422, 214, 150, 150, (255, 209, 107), 0.33, 32)
    add_glow(img, 85, 378, 160, 90, (255, 235, 186), 0.25, 34)

    # subtle print-dot fields (deterministic coordinates, no random module)
    dots = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    dd = ImageDraw.Draw(dots)
    # top-right halftone patch
    for gy in range(8):
        for gx in range(10):
            x = 338 + gx * 14.6
            y = 62 + gy * 11.4
            r = max(0.0, 2.5 - gy * 0.23 - gx * 0.12)
            if r > 0.4:
                dd.ellipse(ellipse_bbox(x + (gy % 2) * 6.4, y, r), fill=(236, 120, 63, int(50 + 11 * (gy < 4))))
    # bottom-left faint halftone below the block/tagline
    for gy in range(3):
        for gx in range(8):
            x = 28 + gx * 12 + (gy % 2) * 5
            y = 325 + gy * 12
            r = 1.2 - gy * 0.22
            if r > 0.2:
                dd.ellipse(ellipse_bbox(x, y, r), fill=(19, 58, 52, 20))
    img.alpha_composite(dots)

    # --- overline ----------------------------------------------------------
    top_layer = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    td = ImageDraw.Draw(top_layer)
    latin = font("rubik", 13.5)
    lw = draw_tracked(td, 30, 21, "SLAY THE SPIRE 2", latin, ink + (255,), 1.9)
    td.line((sc(30 + lw + 12), sc(21 + 13), sc(30 + lw + 31), sc(21 + 13)), fill=ink + (150,), width=sc(1.4))
    draw_tracked(td, 30 + lw + 38, 21, "联机扩展", font("cn", 14, "Bold"), coral + (255,), 1.5)
    img.alpha_composite(top_layer)

    # phone-friendly sticker: slightly rotated, top-right
    _b_badge(img, 360, 15, 126, 38, "手机友好", angle=-2.2)

    # big warm yellow disc behind the room-card fan
    disc = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    dd = ImageDraw.Draw(disc)
    dcx, dcy, dr = 405.0, 222.0, 91.0
    dd.ellipse(ellipse_bbox(dcx + 3, dcy + 5, dr + 1), fill=(19, 58, 52, 40))
    dd.ellipse(ellipse_bbox(dcx, dcy, dr), fill=gold + (255,), outline=ink + (255,), width=sc(3.0))
    dd.ellipse(ellipse_bbox(dcx, dcy, dr - 7.5), outline=(255, 245, 219, 130), width=sc(1.1))
    # a few bold sparkles and an orbit ring
    dd.arc(ellipse_bbox(dcx, dcy, dr + 10, dr + 10), 220, 305, fill=coral + (200,), width=sc(2.4))
    _star4(dd, 468, 145, 11, 3.6, ink + (255,))
    _star4(dd, 340, 289, 7, 2.5, coral + (255,))
    dd.ellipse(ellipse_bbox(479, 281, 3.4), fill=ink + (255,))
    img.alpha_composite(disc)

    # fanned room cards, all local 4x objects
    card_specs = [
        (-18.0, 373.0, 224.0, (132, 209, 188), (255, 244, 220), 1),
        (1.5, 404.0, 221.0, (255, 243, 217), (240, 87, 45), 0),
        (18.0, 438.0, 230.0, (240, 87, 45), (255, 243, 217), 2),
    ]
    for angle, cx, cy, fill, ring_fill, variant in card_specs:
        card = _mini_room_card(fill, coral if fill != coral else ink, ring_fill, variant)
        # dark soft-ish offset shadow tied to the card
        rotated = card.rotate(angle, resample=Image.Resampling.BICUBIC, expand=True)
        probe = Image.new("L", img.size, 0)
        probe.paste(rotated.getchannel("A"), (sc(cx) - rotated.width // 2 + sc(3), sc(cy) - rotated.height // 2 + sc(5)))
        add_mask_layer(img, probe.filter(ImageFilter.GaussianBlur(sc(2.2))), (19, 58, 52), 0.32)
        add_rotated(img, card, (cx, cy), angle)

    # --- headline ----------------------------------------------------------
    t1_top = 57.0
    t1_face = font("cn", 96, "Black")
    # soft paper-tone shadow (small, keeps the crisp printed look)
    t1_mask = text_alpha_mask(26, t1_top, "游戏大厅", t1_face)
    sh = Image.new("L", (SIZE, SIZE), 0)
    sh.paste(t1_mask, (sc(4), sc(4)))
    add_mask_layer(img, sh.filter(ImageFilter.GaussianBlur(sc(0.4))), (204, 128, 66), 0.26)
    b1 = draw_ink(ImageDraw.Draw(img), 26, t1_top, "游戏大厅", t1_face, ink + (255,))

    # second line: thick coral marker block with a slight tilt and ink lettering
    t2_face = font("cn", 134, "Black")
    t2_w, t2_h = ink_size("增强", t2_face)
    block_w = t2_w / SCALE + 40
    block_h = t2_h / SCALE + 20
    bw, bh = sc(block_w), sc(block_h)
    pad = sc(14)
    block = Image.new("RGBA", (bw + pad * 2, bh + pad * 2), (0, 0, 0, 0))
    bd = ImageDraw.Draw(block)
    # ink offset plate then coral plate
    bd.rounded_rectangle((pad + sc(4), pad + sc(6), pad + bw + sc(4), pad + bh + sc(6)), radius=sc(22), fill=ink + (255,))
    bd.rounded_rectangle((pad, pad, pad + bw, pad + bh), radius=sc(22), fill=coral + (255,))
    # tiny cream corner notch detail
    bd.arc((pad + sc(10), pad + sc(10), pad + sc(30), pad + sc(30)), 180, 270, fill=(255, 243, 219, 200), width=sc(1.5))
    draw_ink(bd, (pad + bw / 2) / SCALE, (pad + bh / 2) / SCALE - t2_h / SCALE / 2, "增强", t2_face, ink + (255,), align="center")
    block_center = (28.0 + block_w / 2, b1[3] - 8 + block_h / 2)
    # subtle shadow under the plate
    rot_for_probe = block.rotate(-1.6, resample=Image.Resampling.BICUBIC, expand=True)
    probe = Image.new("L", img.size, 0)
    probe.paste(rot_for_probe.getchannel("A"), (sc(block_center[0]) - rot_for_probe.width // 2 + sc(4), sc(block_center[1]) - rot_for_probe.height // 2 + sc(7)))
    add_mask_layer(img, probe.filter(ImageFilter.GaussianBlur(sc(1.8))), (19, 58, 52), 0.25)
    add_rotated(img, block, block_center, -1.6)

    # little ink star to the right of line 1
    star_layer = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    sd = ImageDraw.Draw(star_layer)
    _star4(sd, 465, 112, 16, 4.5, coral + (255,), rotation=-90)
    _star4(sd, 438, 75, 6, 1.8, ink + (255,), rotation=-90)
    img.alpha_composite(star_layer)

    # --- tagline with a pale highlighter sweep ------------------------------
    tag_y = 300.0
    tag_face = font("cn", 37, "Black")
    tag_text = "开黑，不用再翻服。"
    hl = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    hd = ImageDraw.Draw(hl)
    probe_d = ImageDraw.Draw(Image.new("L", (1, 1)))
    prefix_w = probe_d.textlength("开黑，", font=tag_face)
    core_w = probe_d.textlength("不用再翻服", font=tag_face)
    tag_x = 30.0
    hl_x0 = sc(tag_x) + prefix_w - sc(3)
    hl_x1 = hl_x0 + core_w + sc(6)
    hd.rounded_rectangle((hl_x0, sc(tag_y + 5), hl_x1, sc(tag_y + 41)), radius=sc(7), fill=gold + (230,))
    # little underline flourish after the phrase
    hd.arc(ellipse_bbox(386, tag_y + 22, 17, 12), 280, 70, fill=coral + (230,), width=sc(2.5))
    hd.polygon([scb(396, tag_y + 11), scb(393, tag_y + 2), scb(401, tag_y + 7)], fill=coral + (230,))
    img.alpha_composite(hl)
    draw_ink(ImageDraw.Draw(img), tag_x, tag_y, tag_text, tag_face, ink + (255,))

    # --- footer: dark green ticket with four icon features -------------------
    fx0, fy0, fx1, fy1 = 22.0, 368.0, 490.0, 490.0
    foot = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    fd = ImageDraw.Draw(foot)
    fd.rounded_rectangle((sc(fx0 + 4), sc(fy0 + 5), sc(fx1 + 4), sc(fy1 + 5)), radius=sc(24), fill=(19, 58, 52, 45))
    fd.rounded_rectangle((sc(fx0), sc(fy0), sc(fx1), sc(fy1)), radius=sc(24), fill=ink + (255,))
    fd.rounded_rectangle((sc(fx0 + 6), sc(fy0 + 6), sc(fx1 - 6), sc(fy1 - 6)), radius=sc(19),
                         outline=(255, 244, 220, 34), width=sc(1.0))
    # little gold corner accent / ticket perforations
    for i in range(3):
        fd.ellipse(ellipse_bbox(36 + i * 9, fy0, 1.7), fill=(237, 222, 196, 255))
        fd.ellipse(ellipse_bbox(36 + i * 9, fy1, 1.7), fill=(237, 222, 196, 255))
    img.alpha_composite(foot)

    columns = [
        (80.5, "grid", "全服房间池"),
        (197.5, "filter", "同版本筛选"),
        (314.5, "ticket", "邀请码进房"),
        (427.5, "replay", "一键新开一局"),
    ]
    labels_layer = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    ld = ImageDraw.Draw(labels_layer)
    for i, (cx, kind, label) in enumerate(columns):
        _b_icon_block(img, cx, 412, kind)
        ld.text((sc(cx), sc(449)), label, font=font("cn", 16.5, "Bold"), fill=(248, 239, 220, 250), anchor="mm")
        if i > 0:
            sx = 22 + (468 / 4) * i
            ld.line((sc(sx), sc(390), sc(sx), sc(469)), fill=(248, 239, 220, 40), width=sc(1.0))
    img.alpha_composite(labels_layer)

    # (editorial side caption was removed after the first layout pass; keep the margin calm)

    return img.convert("RGB").resize((PREVIEW, PREVIEW), Image.Resampling.LANCZOS)


def main() -> int:
    image = build()
    if image.size != (PREVIEW, PREVIEW) or image.mode != "RGB":
        print(f"ERROR: unexpected output {image.size} {image.mode}.", file=sys.stderr)
        return 1
    image.save(TARGET, format="PNG", optimize=True)
    data = TARGET.read_bytes()
    print(f"wrote {TARGET} ({image.width}x{image.height}, {len(data)} bytes)")
    print(f"fonts: {', '.join(sorted(USED_FONTS))}")
    print(f"sha256: {hashlib.sha256(data).hexdigest()}")
    if len(data) >= 1024 * 1024:
        print("ERROR: Steam rejects previews of 1 MiB or more.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())