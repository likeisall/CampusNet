#!/usr/bin/env python3
"""Generate all Halcyon brand icons (pure Python + Pillow, reproducible):

  assets/icons/app.ico
      Halcyon kingfisher app icon (16..256 nine sizes; <=40px simplified bold form; 256px PNG).
  assets/icons/tray-{online,reconnecting,failed,idle}-{dark,light}.ico
      Monochrome kingfisher silhouette (dark taskbar = white, light taskbar = #1f1f1f)
      + bottom-right semantic status dot/ring (16..64 seven sizes, 32-bpp BGRA DIB).
  assets/icons/{green,blue,yellow,red}.png
      Toast notification badges (128x128): Halcyon tile + kingfisher + bottom-right glyph badge.

Usage:
  python tools/genicon.py
  python tools/genicon.py --preview path/to/contact_sheet.png
"""

from __future__ import annotations

import argparse
import io
import math
import struct
from pathlib import Path
from typing import Iterable, List, Tuple

from PIL import Image, ImageChops, ImageDraw

Pt = Tuple[float, float]
RGBA = Tuple[int, int, int, int]


def hex_rgba(s: str, alpha: int = 255) -> RGBA:
    s = s.lstrip("#")
    return (int(s[0:2], 16), int(s[2:4], 16), int(s[4:6], 16), alpha)


def lerp_c(a: RGBA, b: RGBA, t: float) -> RGBA:
    t = max(0.0, min(1.0, t))
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(4))  # type: ignore[return-value]


def cubic(p0: Pt, p1: Pt, p2: Pt, p3: Pt, n: int = 28) -> List[Pt]:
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


# ---- Kingfisher Geometry (256x256 canonical design coordinates) -------------
# Iconic Eurasian/Halcyon kingfisher proportion (unmistakably NOT a generic swallow/sparrow):
# - Long, straight, sharp dagger beak pointing upper-right (signature kingfisher silhouette)
# - Sleek streamlined crown flowing smoothly into the beak
# - Swept aerodynamic wing arched cleanly back-left with crisp feather tip
# - Streamlined curved chest + compact short kingfisher tail pointing lower-left

def kingfisher_body_pts() -> List[Pt]:
    """Main outer silhouette of the Halcyon kingfisher (256x256 design space)."""
    pts: List[Pt] = [(236.0, 68.0)]  # iconic long sharp dagger beak tip
    # Upper dagger beak -> sleek forehead -> compact crown
    pts += quad((236.0, 68.0), (198.0, 69.0), (168.0, 73.0), 18)
    pts += cubic((168.0, 73.0), (154.0, 58.0), (132.0, 59.0), (118.0, 76.0), 24)
    # Sleek nape -> swept-back diving wing crest
    pts += cubic((118.0, 76.0), (102.0, 88.0), (78.0, 82.0), (42.0, 62.0), 28)
    # Swept wing trailing edge (crisp pointed feather sweep)
    pts += cubic((42.0, 62.0), (50.0, 96.0), (68.0, 124.0), (96.0, 140.0), 28)
    # Short, crisp kingfisher tail (compact stubby wedge)
    pts += quad((96.0, 140.0), (72.0, 160.0), (56.0, 178.0), 14)
    pts += quad((56.0, 178.0), (74.0, 180.0), (94.0, 172.0), 14)
    # Streamlined curved belly & chest rising smoothly to throat
    pts += cubic((94.0, 172.0), (138.0, 180.0), (174.0, 148.0), (176.0, 102.0), 32)
    # Crisp lower beak edge converging to needle-sharp tip
    pts += quad((176.0, 102.0), (192.0, 86.0), (236.0, 68.0), 18)
    return pts


def kingfisher_breast_pts() -> List[Pt]:
    """Signature warm Halcyon amber-chestnut breast crescent (inside main silhouette)."""
    pts: List[Pt] = [(170.0, 101.0)]
    pts += cubic((170.0, 101.0), (166.0, 142.0), (134.0, 168.0), (102.0, 166.0), 28)
    pts += cubic((102.0, 166.0), (122.0, 152.0), (138.0, 130.0), (146.0, 104.0), 24)
    pts += quad((146.0, 104.0), (158.0, 96.0), (170.0, 101.0), 12)
    return pts


def kingfisher_wing_accent_pts() -> List[Pt]:
    """Sleek cool-cyan inner wing feather layer for depth at larger app icon sizes."""
    pts: List[Pt] = [(54.0, 74.0)]
    pts += cubic((54.0, 74.0), (84.0, 90.0), (108.0, 100.0), (130.0, 114.0), 22)
    pts += cubic((130.0, 114.0), (108.0, 132.0), (80.0, 130.0), (54.0, 74.0), 22)
    return pts


def kingfisher_eye() -> Tuple[float, float, float]:
    return (156.0, 81.0, 4.9)


# ---- Gradient & Tile Helpers ------------------------------------------------

def make_halcyon_tile(dim: int, cut_circle: Tuple[float, float, float] | None = None) -> Image.Image:
    """Deep jewel Halcyon teal-blue rounded-square tile with subtle top sheen."""
    s = dim / 256.0
    # Compute smooth gradient at 128x128 and upscale cleanly (fast + silky smooth)
    gdim = 128
    gs = gdim / 256.0
    c0 = hex_rgba("#16A3B0")
    c1 = hex_rgba("#0B6E82")
    c2 = hex_rgba("#06465C")
    grad_small = Image.new("RGBA", (gdim, gdim))
    px = grad_small.load()
    x1, y1 = 8.0 + 0.12 * 240.0, 8.0
    x2, y2 = 8.0 + 0.88 * 240.0, 248.0
    dx, dy = x2 - x1, y2 - y1
    l2 = dx * dx + dy * dy
    for py in range(gdim):
        uy = (py + 0.5) / gs
        sheen_t = max(0.0, 1.0 - max(0.0, (uy - 8.0) / 118.0))
        sheen_a = 0.16 * sheen_t
        for px_i in range(gdim):
            ux = (px_i + 0.5) / gs
            t = ((ux - x1) * dx + (uy - y1) * dy) / l2
            if t <= 0.52:
                base = lerp_c(c0, c1, max(0.0, t) / 0.52)
            else:
                base = lerp_c(c1, c2, (min(1.0, t) - 0.52) / 0.48)
            if sheen_a > 0:
                r = int(round(255 * sheen_a + base[0] * (1 - sheen_a)))
                g = int(round(255 * sheen_a + base[1] * (1 - sheen_a)))
                b = int(round(255 * sheen_a + base[2] * (1 - sheen_a)))
                px[px_i, py] = (r, g, b, 255)
            else:
                px[px_i, py] = base
    grad = grad_small.resize((dim, dim), Image.Resampling.BILINEAR)

    mask = Image.new("L", (dim, dim), 0)
    md = ImageDraw.Draw(mask)
    md.rounded_rectangle([8 * s, 8 * s, 248 * s, 248 * s], radius=56 * s, fill=255)
    if cut_circle is not None:
        cx, cy, cr = cut_circle
        md.ellipse([(cx - cr) * s, (cy - cr) * s, (cx + cr) * s, (cy + cr) * s], fill=0)

    out = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)
    return out


def draw_kingfisher_app(
    canvas: Image.Image,
    scale_k: float = 1.0,
    dx: float = 0.0,
    dy: float = 0.0,
    simplified: bool = False,
    cut_circle: Tuple[float, float, float] | None = None,
) -> None:
    dim = canvas.size[0]
    s = dim / 256.0
    tx = (128.0 - 128.0 * scale_k + dx) * s
    ty = (128.0 - 128.0 * scale_k + dy) * s
    ks = scale_k * s

    bird_layer = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    d = ImageDraw.Draw(bird_layer)

    # Soft shadow under bird (only in large detailed icon)
    if not simplified:
        shadow_pts = scale_pts(kingfisher_body_pts(), ks, tx, ty + 6.0 * s)
        d.polygon(shadow_pts, fill=(4, 42, 58, 56))

    # Crisp white body
    body_pts = scale_pts(kingfisher_body_pts(), ks, tx, ty)
    d.polygon(body_pts, fill=(255, 255, 255, 255))

    # Subtle cool-cyan wing layering at large sizes
    if not simplified:
        wing_pts = scale_pts(kingfisher_wing_accent_pts(), ks, tx, ty)
        d.polygon(wing_pts, fill=hex_rgba("#CFF1F7", 230))

    # Warm Halcyon amber-orange breast accent
    breast_pts = scale_pts(kingfisher_breast_pts(), ks, tx, ty)
    d.polygon(breast_pts, fill=hex_rgba("#F2913D", 255))

    # Eye dot (deep halcyon teal)
    ex, ey, er = kingfisher_eye()
    if simplified:
        er *= 1.15
    cx, cy, r = ex * ks + tx, ey * ks + ty, er * ks
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=hex_rgba("#06465C", 255))

    if cut_circle is not None:
        mask = bird_layer.split()[3]
        md = ImageDraw.Draw(mask)
        ccx, ccy, ccr = cut_circle
        md.ellipse([(ccx - ccr) * s, (ccy - ccr) * s, (ccx + ccr) * s, (ccy + ccr) * s], fill=0)
        bird_layer.putalpha(mask)

    canvas.alpha_composite(bird_layer)


def render_app_icon(size: int) -> Image.Image:
    work = max(512, size * 4)
    simplified = size <= 40
    img = make_halcyon_tile(work)
    if simplified:
        draw_kingfisher_app(img, scale_k=1.08, dx=-2.0, dy=2.0, simplified=True)
    else:
        draw_kingfisher_app(img, scale_k=0.98, dx=-2.0, dy=2.0, simplified=False)
    return img.resize((size, size), Image.Resampling.LANCZOS)


def render_toast_badge(badge_hex: str, glyph: str, size: int = 128) -> Image.Image:
    work = 512
    s = work / 256.0
    cut = (200.0, 200.0, 58.0)
    img = make_halcyon_tile(work, cut_circle=cut)
    draw_kingfisher_app(img, scale_k=0.94, dx=-10.0, dy=-8.0, simplified=False, cut_circle=cut)

    d = ImageDraw.Draw(img)
    cx, cy, r = 200.0 * s, 200.0 * s, 48.0 * s
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=hex_rgba(badge_hex))

    w = int(round(13 * s))
    white = (255, 255, 255, 255)
    if glyph == "check":
        pts = [(178 * s, 201 * s), (194 * s, 217 * s), (223 * s, 186 * s)]
        d.line(pts, fill=white, width=w, joint="curve")
        for px, py in pts:
            rr = w / 2
            d.ellipse([px - rr, py - rr, px + rr, py + rr], fill=white)
    elif glyph == "bang":
        p1, p2 = (200 * s, 174 * s), (200 * s, 206 * s)
        d.line([p1, p2], fill=white, width=int(round(14 * s)))
        rr = 7 * s
        for px, py in (p1, p2):
            d.ellipse([px - rr, py - rr, px + rr, py + rr], fill=white)
        d.ellipse([200 * s - 8 * s, 224 * s - 8 * s, 200 * s + 8 * s, 224 * s + 8 * s], fill=white)
    elif glyph == "cross":
        for a, b in [((182 * s, 182 * s), (218 * s, 218 * s)), ((218 * s, 182 * s), (182 * s, 218 * s))]:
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
    """Monochrome kingfisher silhouette on 64x64 grid + bottom-right semantic status indicator."""
    work = 512  # 8x supersampling for 64px design space
    s = work / 64.0

    # Render kingfisher mask in 64x64 space (bold framing for crisp 16-24px taskbar readability)
    glyph_mask = Image.new("L", (work, work), 0)
    gd = ImageDraw.Draw(glyph_mask)
    k = 0.295 * s
    tx = -9.2 * s
    ty = -8.5 * s
    body = scale_pts(kingfisher_body_pts(), k, tx, ty)
    gd.polygon(body, fill=255)

    # Punch crisp eye cutout so the silhouette reads unmistakably as a kingfisher
    ex, ey, er = kingfisher_eye()
    ecx, ecy, ecr = ex * k + tx, ey * k + ty, (er * 1.25) * k
    gd.ellipse([ecx - ecr, ecy - ecr, ecx + ecr, ecy + ecr], fill=0)

    # Carve clean circular gap for bottom-right status dot (cx=50, cy=50, r=15)
    gd.ellipse([(50 - 15) * s, (50 - 15) * s, (50 + 15) * s, (50 + 15) * s], fill=0)

    if glyph_op < 0.999:
        glyph_mask = glyph_mask.point(lambda v: int(round(v * glyph_op)))

    fg = hex_rgba(fg_hex)
    img = Image.new("RGBA", (work, work), (0, 0, 0, 0))
    solid_fg = Image.new("RGBA", (work, work), (fg[0], fg[1], fg[2], 255))
    img.paste(solid_fg, (0, 0), glyph_mask)

    # Draw bottom-right status dot or hollow ring
    dot = hex_rgba(dot_hex)
    dot_layer = Image.new("RGBA", (work, work), (0, 0, 0, 0))
    dd = ImageDraw.Draw(dot_layer)
    cx, cy = 50.0 * s, 50.0 * s
    r_out = 10.8 * s
    dd.ellipse([cx - r_out, cy - r_out, cx + r_out, cy + r_out], fill=dot)
    if hollow:
        r_in = 5.4 * s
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
    """Create a crisp contact sheet for visual QA of app, tray (dark+light), and toast icons."""
    sheet = Image.new("RGBA", (920, 460), hex_rgba("#F4F4F6"))
    d = ImageDraw.Draw(sheet)

    # Row 1: App icon at 256, 64, 48, 32, 16 on light & dark panels
    d.rounded_rectangle([20, 20, 900, 296], radius=16, fill=(255, 255, 255, 255), outline=hex_rgba("#E3E3E8"))
    app256 = render_app_icon(256)
    sheet.alpha_composite(app256, (36, 30))
    x = 320
    for sz in (64, 48, 32, 24, 16):
        im = render_app_icon(sz)
        sheet.alpha_composite(im, (x, 120 - sz // 2))
        x += sz + 22

    # Toast badges in right half of Row 1
    tx = 320
    for _, col, glyph in [
        ("green", "#22c55e", "check"),
        ("blue", "#3b82f6", "check"),
        ("yellow", "#f59e0b", "bang"),
        ("red", "#ef4444", "cross"),
    ]:
        tb = render_toast_badge(col, glyph, 96)
        sheet.alpha_composite(tb, (tx, 180))
        tx += 116

    # Row 2: Dark taskbar strip & Light taskbar strip (tray icons at 32px + 64px)
    d.rounded_rectangle([20, 316, 450, 440], radius=14, fill=hex_rgba("#1E1E22"))
    d.rounded_rectangle([470, 316, 900, 440], radius=14, fill=hex_rgba("#ECEEF2"), outline=hex_rgba("#D8DCE3"))
    for idx, (_, col, hollow, op) in enumerate(TRAY_STATES):
        dx_dark = 46 + idx * 96
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#ffffff", 48), (dx_dark, 336))
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#ffffff", 24), (dx_dark + 12, 400))

        dx_light = 496 + idx * 96
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#1f1f1f", 48), (dx_light, 336))
        sheet.alpha_composite(render_tray_icon(col, hollow, op, "#1f1f1f", 24), (dx_light + 12, 400))

    out_path.parent.mkdir(parents=True, exist_ok=True)
    sheet.convert("RGB").save(out_path, format="PNG")


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate Halcyon brand icons")
    parser.add_argument("--out-dir", default="assets/icons", help="Output icons directory")
    parser.add_argument("--preview", default="", help="Optional contact sheet PNG path")
    args = parser.parse_args()

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    tray_sizes = [16, 20, 24, 32, 40, 48, 64]
    for st_name, col, hollow, op in TRAY_STATES:
        for theme_name, fg in [("dark", "#ffffff"), ("light", "#1f1f1f")]:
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

    if args.preview:
        render_preview_sheet(Path(args.preview))
        print(f"preview   {args.preview}")


if __name__ == "__main__":
    main()
