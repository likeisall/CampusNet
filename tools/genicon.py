#!/usr/bin/env python3
"""Generate all Halcyon monochrome minimalist brand icons (pure Python + Pillow, reproducible):

  assets/icons/app.ico
      Deep obsidian-charcoal rounded tile + pure white perched kingfisher silhouette
      (16..256 nine sizes; <=40px optically boosted; 256px PNG, <=128px 32-bpp BGRA DIB).
  assets/icons/tray-{online,reconnecting,failed,idle}-{dark,light}.ico
      Pure monochrome perched kingfisher silhouette (white on dark taskbar, #1d1d1f on light)
      + minimal bottom-right semantic status dot/ring (16..64 seven sizes).
  assets/icons/{green,blue,yellow,red}.png
      Toast notification badges (128x128): obsidian tile + white kingfisher + corner glyph.
  assets/icons/logo-{light,dark}.png
      Theme-adaptive README hero emblems (256x256): frosted pearl tile + obsidian kingfisher
      for light pages, deep obsidian tile + white kingfisher for dark pages.

Usage:
  python tools/genicon.py
  python tools/genicon.py --preview path/to/contact_sheet.png
  python tools/genicon.py --print-svg
"""

from __future__ import annotations

import argparse
import io
import struct
from pathlib import Path
from typing import Iterable, List, Tuple

from PIL import Image, ImageDraw, ImageFilter

Pt = Tuple[float, float]
RGBA = Tuple[int, int, int, int]


def hex_rgba(s: str, alpha: int = 255) -> RGBA:
    s = s.lstrip("#")
    return (int(s[0:2], 16), int(s[2:4], 16), int(s[4:6], 16), alpha)


def lerp_c(a: RGBA, b: RGBA, t: float) -> RGBA:
    t = max(0.0, min(1.0, t))
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(4))  # type: ignore[return-value]


def cubic(p0: Pt, p1: Pt, p2: Pt, p3: Pt, n: int = 32) -> List[Pt]:
    out: List[Pt] = []
    for i in range(1, n + 1):
        t = i / n
        u = 1.0 - t
        x = u**3 * p0[0] + 3 * u**2 * t * p1[0] + 3 * u * t**2 * p2[0] + t**3 * p3[0]
        y = u**3 * p0[1] + 3 * u**2 * t * p1[1] + 3 * u * t**2 * p2[1] + t**3 * p3[1]
        out.append((x, y))
    return out


def quad(p0: Pt, c: Pt, p1: Pt, n: int = 20) -> List[Pt]:
    out: List[Pt] = []
    for i in range(1, n + 1):
        t = i / n
        u = 1.0 - t
        x = u * u * p0[0] + 2 * u * t * c[0] + t * t * p1[0]
        y = u * u * p0[1] + 2 * u * t * c[1] + t * t * p1[1]
        out.append((x, y))
    return out


def scale_pts(pts: Iterable[Pt], s: float, tx: float = 0.0, ty: float = 0.0) -> List[Pt]:
    return [(x * s + tx, y * s + ty) for x, y in pts]


# ---- Perched Minimalist Kingfisher Geometry (256x256 canonical design space) ----
# Calm, poised side-profile perched kingfisher (Halcyon):
# - Straight, confident horizontal dagger beak pointing right (unmistakably kingfisher)
# - Domed sculptural crown flowing cleanly down a sleek arched back
# - Compact, neat short kingfisher tail (distinct from long-tailed magpie/swallow)
# - Proud rounded breast curving smoothly back to the tail root
# - One razor-clean negative-space wing crescent + crisp eye cutout for instant clarity

def kingfisher_body_pts(bold: bool = False) -> List[Pt]:
    """Outer silhouette of the perched monochrome Halcyon kingfisher (256x256 space).

    Sculptural side-profile perched kingfisher:
    - Sleek domed kingfisher crown flowing smoothly into a long straight horizontal dagger beak
    - Poised sloping back with a subtle geometric wingtip-to-tail step
    - Compact short wedge tail (unmistakably kingfisher, never long-tailed magpie/swallow)
    - Proud, full rounded breast gliding seamlessly into the lower beak
    """
    beak_tip = (231.0, 71.0)
    beak_top = (172.0, 60.0 if bold else 62.0)
    beak_bot = (170.0, 86.0 if bold else 84.0)

    pts: List[Pt] = [beak_tip]
    # Long straight upper dagger beak -> smooth tangential forehead -> sleek kingfisher crown
    pts += quad(beak_tip, (202.0, 64.5 if bold else 65.5), beak_top, 20)
    pts += cubic(beak_top, (161.0, 44.0), (130.0, 41.0), (110.0, 56.0), 34)
    # Sleek swept nape -> smooth arched folded wing back -> crisp wingtip
    pts += cubic((110.0, 56.0), (92.0, 70.0), (74.0, 102.0), (57.0, 156.0), 34)
    # Tiny crisp geometric step between folded wingtip and compact short kingfisher tail
    pts += quad((57.0, 156.0), (61.0, 160.0), (65.0, 161.0), 8)
    # Compact stubby kingfisher tail wedge
    pts += quad((65.0, 161.0), (53.0, 182.0), (43.0, 199.0), 16)
    pts += quad((43.0, 199.0), (59.0, 200.0), (75.0, 187.0), 16)
    # Tail-to-belly transition -> proud full rounded breast -> smooth throat into lower beak
    pts += quad((75.0, 187.0), (83.0, 181.0), (92.0, 178.0), 10)
    pts += cubic((92.0, 178.0), (148.0, 191.0), (186.0, 148.0), (174.0, 99.0), 38)
    pts += quad((174.0, 99.0), (171.0, 90.0), beak_bot, 12)
    # Crisp straight lower beak converging cleanly to dagger tip
    pts += quad(beak_bot, (200.0, 80.5 if bold else 79.0), beak_tip, 20)
    return pts


def kingfisher_wing_cut_pts(bold: bool = False) -> List[Pt]:
    """Minimalist negative-space crescent separating folded wing from proud breast."""
    w = 2.6 if bold else 0.0
    p_top = (128.0, 93.0)
    p_bot = (66.0, 162.0)
    pts: List[Pt] = [p_top]
    # Breast-facing graceful sweeping arc (mirrors the proud chest curvature)
    pts += cubic(p_top, (124.0 + w, 124.0), (102.0 + w, 149.0), p_bot, 30)
    # Wing-facing clean return arc forming a refined tapered crescent
    pts += cubic(p_bot, (90.0 - w * 0.6, 139.0), (109.0 - w * 0.5, 114.0), p_top, 30)
    return pts


def kingfisher_eye(bold: bool = False) -> Tuple[float, float, float]:
    return (151.0, 68.0, 7.8 if bold else 6.4)


def kingfisher_svg_24() -> str:
    """Exact 24x24 viewBox SVG path (evenodd) matching the canonical perched kingfisher."""
    s = 24.0 / 256.0
    f = lambda v: f"{v * s:.2f}"
    ex, ey, er = kingfisher_eye(bold=True)
    body = (
        f"M{f(231)} {f(71)}"
        f" Q{f(202)} {f(65)} {f(172)} {f(61)}"
        f" C{f(161)} {f(44)} {f(130)} {f(41)} {f(110)} {f(56)}"
        f" C{f(92)} {f(70)} {f(74)} {f(102)} {f(57)} {f(156)}"
        f" Q{f(61)} {f(160)} {f(65)} {f(161)}"
        f" Q{f(53)} {f(182)} {f(43)} {f(199)}"
        f" Q{f(59)} {f(200)} {f(75)} {f(187)}"
        f" Q{f(83)} {f(181)} {f(92)} {f(178)}"
        f" C{f(148)} {f(191)} {f(186)} {f(148)} {f(174)} {f(99)}"
        f" Q{f(171)} {f(90)} {f(170)} {f(85)}"
        f" Q{f(200)} {f(80)} {f(231)} {f(71)} Z"
    )
    wing = (
        f" M{f(128)} {f(93)}"
        f" C{f(126.6)} {f(124)} {f(104.6)} {f(149)} {f(66)} {f(162)}"
        f" C{f(88.4)} {f(139)} {f(107.7)} {f(114)} {f(128)} {f(93)} Z"
    )
    eye = (
        f" M{f(ex)} {f(ey - er)}"
        f" a{f(er)} {f(er)} 0 1 0 0 {f(2 * er)}"
        f" a{f(er)} {f(er)} 0 1 0 0 {f(-2 * er)} Z"
    )
    return body + wing + eye


# ---- Monochrome Obsidian Tile & Silhouette Renderers -------------------------

def make_obsidian_tile(dim: int, cut_circle: Tuple[float, float, float] | None = None) -> Image.Image:
    """Deep matte charcoal-obsidian rounded tile with whisper-thin rim sheen (Linear/Raycast style)."""
    s = dim / 256.0
    gdim = 128
    gs = gdim / 256.0
    c_top = hex_rgba("#27272C")
    c_mid = hex_rgba("#18181B")
    c_bot = hex_rgba("#101013")

    grad_small = Image.new("RGBA", (gdim, gdim))
    px = grad_small.load()
    for py in range(gdim):
        uy = (py + 0.5) / gs
        t = max(0.0, min(1.0, (uy - 8.0) / 240.0))
        if t <= 0.45:
            base = lerp_c(c_top, c_mid, t / 0.45)
        else:
            base = lerp_c(c_mid, c_bot, (t - 0.45) / 0.55)
        for px_i in range(gdim):
            px[px_i, py] = base
    grad = grad_small.resize((dim, dim), Image.Resampling.BILINEAR)

    # Outer rounded-square mask
    mask = Image.new("L", (dim, dim), 0)
    md = ImageDraw.Draw(mask)
    md.rounded_rectangle([8 * s, 8 * s, 248 * s, 248 * s], radius=58 * s, fill=255)
    if cut_circle is not None:
        cx, cy, cr = cut_circle
        md.ellipse([(cx - cr) * s, (cy - cr) * s, (cx + cr) * s, (cy + cr) * s], fill=0)

    out = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)

    # Subtle 1.5px inner rim highlight (makes obsidian tile pop cleanly on dark taskbars too)
    rim = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    rd = ImageDraw.Draw(rim)
    w_rim = max(1, int(round(2.4 * s)))
    rd.rounded_rectangle(
        [9.2 * s, 9.2 * s, 246.8 * s, 246.8 * s],
        radius=56.8 * s,
        outline=(255, 255, 255, 28),
        width=w_rim,
    )
    if cut_circle is not None:
        ra = rim.split()[3]
        rad = ImageDraw.Draw(ra)
        cx, cy, cr = cut_circle
        rad.ellipse([(cx - cr) * s, (cy - cr) * s, (cx + cr) * s, (cy + cr) * s], fill=0)
        rim.putalpha(ra)
    out.alpha_composite(rim)
    return out


def make_kingfisher_mask(
    dim: int,
    scale_k: float = 1.0,
    dx: float = 0.0,
    dy: float = 0.0,
    bold: bool = False,
    cut_circle: Tuple[float, float, float] | None = None,
) -> Image.Image:
    """Pure monochrome alpha mask of the perched kingfisher (with wing crescent & eye punched out)."""
    s = dim / 256.0
    tx = (128.0 - 128.0 * scale_k + dx) * s
    ty = (128.0 - 128.0 * scale_k + dy) * s
    ks = scale_k * s

    mask = Image.new("L", (dim, dim), 0)
    d = ImageDraw.Draw(mask)
    d.polygon(scale_pts(kingfisher_body_pts(bold=bold), ks, tx, ty), fill=255)
    d.polygon(scale_pts(kingfisher_wing_cut_pts(bold=bold), ks, tx, ty), fill=0)

    ex, ey, er = kingfisher_eye(bold=bold)
    ecx, ecy, ecr = ex * ks + tx, ey * ks + ty, er * ks
    d.ellipse([ecx - ecr, ecy - ecr, ecx + ecr, ecy + ecr], fill=0)

    if cut_circle is not None:
        ccx, ccy, ccr = cut_circle
        d.ellipse([(ccx - ccr) * s, (ccy - ccr) * s, (ccx + ccr) * s, (ccy + ccr) * s], fill=0)
    return mask


def draw_kingfisher_on_tile(
    canvas: Image.Image,
    scale_k: float = 1.0,
    dx: float = 0.0,
    dy: float = 0.0,
    bold: bool = False,
    cut_circle: Tuple[float, float, float] | None = None,
) -> None:
    dim = canvas.size[0]
    s = dim / 256.0

    # Whisper-soft drop shadow under pure white silhouette on large sizes
    if not bold:
        sh_mask = make_kingfisher_mask(dim, scale_k=scale_k, dx=dx, dy=dy + 4.5, bold=False, cut_circle=cut_circle)
        sh_mask = sh_mask.point(lambda v: int(round(v * 0.28)))
        sh = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
        sh.paste((0, 0, 0, 255), (0, 0), sh_mask)
        canvas.alpha_composite(sh)

    fg_mask = make_kingfisher_mask(dim, scale_k=scale_k, dx=dx, dy=dy, bold=bold, cut_circle=cut_circle)
    fg = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    fg.paste((255, 255, 255, 255), (0, 0), fg_mask)
    canvas.alpha_composite(fg)


def render_app_icon(size: int) -> Image.Image:
    work = max(512, size * 4)
    bold = size <= 40
    img = make_obsidian_tile(work)
    if bold:
        draw_kingfisher_on_tile(img, scale_k=0.96, dx=-3.0, dy=4.0, bold=True)
    else:
        draw_kingfisher_on_tile(img, scale_k=0.90, dx=-3.0, dy=4.0, bold=False)
    return img.resize((size, size), Image.Resampling.LANCZOS)


def make_pearl_tile(dim: int) -> Image.Image:
    """Soft frosted-pearl rounded tile with subtle ambient shadow for light-mode README hero."""
    s = dim / 256.0
    gdim = 128
    gs = gdim / 256.0
    c_top = hex_rgba("#FAFAFB")
    c_mid = hex_rgba("#F2F3F6")
    c_bot = hex_rgba("#E5E7EB")

    grad_small = Image.new("RGBA", (gdim, gdim))
    px = grad_small.load()
    for py in range(gdim):
        uy = (py + 0.5) / gs
        t = max(0.0, min(1.0, (uy - 10.0) / 236.0))
        if t <= 0.5:
            base = lerp_c(c_top, c_mid, t / 0.5)
        else:
            base = lerp_c(c_mid, c_bot, (t - 0.5) / 0.5)
        for px_i in range(gdim):
            px[px_i, py] = base
    grad = grad_small.resize((dim, dim), Image.Resampling.BILINEAR)

    canvas = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))

    # Gentle bottom-biased ambient elevation shadow
    sh = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    sd = ImageDraw.Draw(sh)
    sd.rounded_rectangle([11 * s, 14 * s, 245 * s, 248 * s], radius=56 * s, fill=(0, 0, 0, 22))
    sh = sh.filter(ImageFilter.GaussianBlur(radius=4.5 * s))
    canvas.alpha_composite(sh)

    # Frosted rounded tile
    mask = Image.new("L", (dim, dim), 0)
    md = ImageDraw.Draw(mask)
    md.rounded_rectangle([10 * s, 9 * s, 246 * s, 245 * s], radius=56 * s, fill=255)
    tile = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    tile.paste(grad, (0, 0), mask)

    # Whisper-crisp hairline outline so the top edge separates cleanly on pure white pages
    rim = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    rd = ImageDraw.Draw(rim)
    rd.rounded_rectangle(
        [11 * s, 10 * s, 245 * s, 244 * s],
        radius=55 * s,
        outline=(0, 0, 0, 24),
        width=max(1, int(round(2.0 * s))),
    )
    tile.alpha_composite(rim)
    canvas.alpha_composite(tile)
    return canvas


def render_readme_logo(size: int = 256, dark: bool = False) -> Image.Image:
    """Theme-adaptive README hero logo matching the canonical Halcyon kingfisher."""
    if dark:
        return render_app_icon(size)
    work = max(512, size * 2)
    img = make_pearl_tile(work)
    fg_mask = make_kingfisher_mask(work, scale_k=0.88, dx=-3.0, dy=3.0, bold=False)
    fg = Image.new("RGBA", (work, work), (0, 0, 0, 0))
    fg.paste(hex_rgba("#18181B"), (0, 0), fg_mask)
    img.alpha_composite(fg)
    return img.resize((size, size), Image.Resampling.LANCZOS)


def render_toast_badge(badge_hex: str, glyph: str, size: int = 128) -> Image.Image:
    work = 512
    s = work / 256.0
    cut = (198.0, 198.0, 56.0)
    img = make_obsidian_tile(work, cut_circle=cut)
    draw_kingfisher_on_tile(img, scale_k=0.84, dx=-14.0, dy=-8.0, bold=False, cut_circle=cut)

    d = ImageDraw.Draw(img)
    cx, cy, r = 198.0 * s, 198.0 * s, 46.0 * s
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=hex_rgba(badge_hex))

    w = int(round(13 * s))
    white = (255, 255, 255, 255)
    if glyph == "check":
        pts = [(177 * s, 199 * s), (192 * s, 214 * s), (221 * s, 184 * s)]
        d.line(pts, fill=white, width=w, joint="curve")
        for px, py in pts:
            rr = w / 2
            d.ellipse([px - rr, py - rr, px + rr, py + rr], fill=white)
    elif glyph == "bang":
        p1, p2 = (198 * s, 173 * s), (198 * s, 204 * s)
        d.line([p1, p2], fill=white, width=int(round(14 * s)))
        rr = 7 * s
        for px, py in (p1, p2):
            d.ellipse([px - rr, py - rr, px + rr, py + rr], fill=white)
        d.ellipse([198 * s - 8 * s, 222 * s - 8 * s, 198 * s + 8 * s, 222 * s + 8 * s], fill=white)
    elif glyph == "cross":
        for a, b in [((180 * s, 180 * s), (216 * s, 216 * s)), ((216 * s, 180 * s), (180 * s, 216 * s))]:
            d.line([a, b], fill=white, width=w)
            rr = w / 2
            for px, py in (a, b):
                d.ellipse([px - rr, py - rr, px + rr, py + rr], fill=white)

    return img.resize((size, size), Image.Resampling.LANCZOS)


TRAY_STATES = [
    ("online", "#22c55e", False, 1.0),
    ("reconnecting", "#f59e0b", True, 1.0),
    ("failed", "#ef4444", False, 0.45),
    ("idle", "#9ca3af", False, 0.45),
]


def render_tray_icon(dot_hex: str, hollow: bool, glyph_op: float, fg_hex: str, size: int) -> Image.Image:
    """Pure monochrome perched kingfisher silhouette + minimal bottom-right semantic status dot/ring."""
    work = 512  # 8x supersampling for 64px grid
    s = work / 256.0

    # Bold framing on 256x256 space with clean cutout for bottom-right status dot (cx=206, cy=206, r=50)
    glyph_mask = make_kingfisher_mask(
        work,
        scale_k=1.24,
        dx=-10.0,
        dy=-6.0,
        bold=True,
        cut_circle=(206.0, 206.0, 50.0),
    )
    if glyph_op < 0.999:
        glyph_mask = glyph_mask.point(lambda v: int(round(v * glyph_op)))

    fg = hex_rgba(fg_hex)
    img = Image.new("RGBA", (work, work), (0, 0, 0, 0))
    img.paste((fg[0], fg[1], fg[2], 255), (0, 0), glyph_mask)

    # Bottom-right semantic status dot or hollow ring
    dot = hex_rgba(dot_hex)
    dot_layer = Image.new("RGBA", (work, work), (0, 0, 0, 0))
    dd = ImageDraw.Draw(dot_layer)
    cx, cy = 206.0 * s, 206.0 * s
    r_out = 38.0 * s
    dd.ellipse([cx - r_out, cy - r_out, cx + r_out, cy + r_out], fill=dot)
    if hollow:
        r_in = 19.0 * s
        a = dot_layer.split()[3]
        ad = ImageDraw.Draw(a)
        ad.ellipse([cx - r_in, cy - r_in, cx + r_in, cy + r_in], fill=0)
        dot_layer.putalpha(a)

    img.alpha_composite(dot_layer)
    return img.resize((size, size), Image.Resampling.LANCZOS)


# ---- ICO Writer (exact 32-bpp BGRA DIB for <=128px, PNG for 256px) ----------

def encode_dib_32bpp(img: Image.Image) -> bytes:
    w, h = img.size
    assert w == h
    mask_row = ((w + 31) // 32) * 4
    hdr = struct.pack("<IIIHHIIIIII", 40, w, h * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    rgba = img.convert("RGBA")
    px = rgba.load()
    rows = bytearray()
    for y in range(h - 1, -1, -1):
        for x in range(w):
            r, g, b, a = px[x, y]
            rows.extend((b, g, r, a))
    return hdr + bytes(rows) + bytes(mask_row * h)


def encode_png(img: Image.Image) -> bytes:
    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def build_ico(frames: List[Tuple[int, Image.Image]]) -> bytes:
    encoded: List[Tuple[int, bytes]] = []
    for sz, im in frames:
        data = encode_png(im) if sz >= 256 else encode_dib_32bpp(im)
        encoded.append((sz, data))

    out = bytearray(struct.pack("<HHH", 0, 1, len(encoded)))
    offset = 6 + 16 * len(encoded)
    for sz, data in encoded:
        dim_b = 0 if sz >= 256 else sz
        out.extend(struct.pack("<BBBBHHII", dim_b, dim_b, 0, 0, 1, 32, len(data), offset))
        offset += len(data)
    for _, data in encoded:
        out.extend(data)
    return bytes(out)


def render_preview_sheet(out_path: Path) -> None:
    """Create a rich visual QA contact sheet: app icon (light/dark/sizes), sidebar emblem, toasts, tray icons."""
    sheet = Image.new("RGBA", (960, 560), hex_rgba("#F4F4F6"))
    d = ImageDraw.Draw(sheet)

    # Top-left: App icon 256 on pure white + sizes 64/48/32/24/16 on both light & dark taskbars
    d.rounded_rectangle([20, 20, 940, 316], radius=16, fill=(255, 255, 255, 255), outline=hex_rgba("#E3E3E8"))
    app256 = render_app_icon(256)
    sheet.alpha_composite(app256, (38, 38))

    # Light taskbar strip for app icon sizes
    d.rounded_rectangle([320, 36, 636, 114], radius=12, fill=hex_rgba("#F1F2F5"), outline=hex_rgba("#E2E4EA"))
    x = 336
    for sz in (48, 32, 24, 16):
        sheet.alpha_composite(render_app_icon(sz), (x, 75 - sz // 2))
        x += sz + 24

    # Dark taskbar strip for app icon sizes
    d.rounded_rectangle([652, 36, 924, 114], radius=12, fill=hex_rgba("#1C1C20"))
    x = 670
    for sz in (48, 32, 24, 16):
        sheet.alpha_composite(render_app_icon(sz), (x, 75 - sz // 2))
        x += sz + 22

    # Pure silhouette mark preview (simulating sidebar logo light + dark)
    d.rounded_rectangle([320, 130, 466, 296], radius=12, fill=hex_rgba("#F0F1F4"), outline=hex_rgba("#E2E4EA"))
    m_light = make_kingfisher_mask(512, scale_k=1.08, dx=-4.0, dy=4.0, bold=True)
    im_ml = Image.new("RGBA", (512, 512), (0, 0, 0, 0))
    im_ml.paste(hex_rgba("#1D1D1F"), (0, 0), m_light)
    sheet.alpha_composite(im_ml.resize((96, 96), Image.Resampling.LANCZOS), (345, 144))
    sheet.alpha_composite(im_ml.resize((22, 22), Image.Resampling.LANCZOS), (382, 256))

    # Toast badges in right half
    tx = 486
    for _, col, glyph in [
        ("green", "#22c55e", "check"),
        ("blue", "#3b82f6", "check"),
        ("yellow", "#f59e0b", "bang"),
        ("red", "#ef4444", "cross"),
    ]:
        tb = render_toast_badge(col, glyph, 96)
        sheet.alpha_composite(tb, (tx, 166))
        tx += 110

    # Bottom row: Dark taskbar & Light taskbar tray icons (48px, 24px, 16px)
    d.rounded_rectangle([20, 336, 470, 540], radius=14, fill=hex_rgba("#1C1C20"))
    d.rounded_rectangle([490, 336, 940, 540], radius=14, fill=hex_rgba("#ECEEF2"), outline=hex_rgba("#D8DCE3"))
    for idx, (_, col, hollow, op) in enumerate(TRAY_STATES):
        dx_dark = 52 + idx * 102
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#ffffff", 48), (dx_dark, 358))
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#ffffff", 24), (dx_dark + 12, 428))
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#ffffff", 16), (dx_dark + 16, 474))

        dx_light = 522 + idx * 102
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#1d1d1f", 48), (dx_light, 358))
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#1d1d1f", 24), (dx_light + 12, 428))
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#1d1d1f", 16), (dx_light + 16, 474))

    out_path.parent.mkdir(parents=True, exist_ok=True)
    sheet.convert("RGB").save(out_path, format="PNG")


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate Halcyon monochrome minimalist brand icons")
    parser.add_argument("--out-dir", default="assets/icons", help="Output icons directory")
    parser.add_argument("--preview", default="", help="Optional contact sheet PNG path")
    parser.add_argument("--print-svg", action="store_true", help="Print 24x24 SVG path for web sidebar logo")
    args = parser.parse_args()

    if args.print_svg:
        print(kingfisher_svg_24())
        return

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    tray_sizes = [16, 20, 24, 32, 40, 48, 64]
    for st_name, col, hollow, op in TRAY_STATES:
        for theme_name, fg in [("dark", "#ffffff"), ("light", "#1d1d1f")]:
            frames = [(sz, render_tray_icon(col, hollow, op, fg, sz)) for sz in tray_sizes]
            dst = out_dir / f"tray-{st_name}-{theme_name}.ico"
            data = build_ico(frames)
            dst.write_bytes(data)
            print(f"generated {dst.as_posix():<44} {len(data):7d} B")

    for name, col, glyph in [
        ("green", "#22c55e", "check"),
        ("blue", "#3b82f6", "check"),
        ("yellow", "#f59e0b", "bang"),
        ("red", "#ef4444", "cross"),
    ]:
        dst = out_dir / f"{name}.png"
        data = encode_png(render_toast_badge(col, glyph, 128))
        dst.write_bytes(data)
        print(f"generated {dst.as_posix():<44} {len(data):7d} B")

    app_sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    app_frames = [(sz, render_app_icon(sz)) for sz in app_sizes]
    app_dst = out_dir / "app.ico"
    app_data = build_ico(app_frames)
    app_dst.write_bytes(app_data)
    print(f"generated {app_dst.as_posix():<44} {len(app_data):7d} B")

    for logo_name, is_dark in [("logo-light.png", False), ("logo-dark.png", True)]:
        logo_dst = out_dir / logo_name
        logo_data = encode_png(render_readme_logo(256, dark=is_dark))
        logo_dst.write_bytes(logo_data)
        print(f"generated {logo_dst.as_posix():<44} {len(logo_data):7d} B")

    if args.preview:
        render_preview_sheet(Path(args.preview))
        print(f"preview   {args.preview}")


if __name__ == "__main__":
    main()
