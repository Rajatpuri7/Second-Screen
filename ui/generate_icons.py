# SPDX-License-Identifier: MIT
"""Build-time high-DPI restrained macOS Sequoia squircle icon generator for Second Screen."""
import io
import math
import os
import struct
from PIL import Image, ImageDraw, ImageFilter

OUT = os.path.dirname(os.path.abspath(__file__))


def squircle_mask(size, power=4.6, pad=0.055):
    m = Image.new("L", (size, size), 0)
    px = m.load()
    c = size / 2.0
    r = size * (0.5 - pad)
    for y in range(size):
        dy = abs((y + 0.5 - c) / r)
        if dy > 1.05:
            continue
        for x in range(size):
            dx = abs((x + 0.5 - c) / r)
            if dx > 1.05:
                continue
            d = (dx ** power + dy ** power) ** (1.0 / power)
            if d <= 0.992:
                px[x, y] = 255
            elif d < 1.012:
                px[x, y] = int(255 * (1.012 - d) / 0.020)
    return m


def render_master(size=1024):
    # Restrained macOS hardware-utility gradient: brushed dark slate-graphite (#3A3C42 -> #1C1D22)
    # Clean, calm, zero neon purple/cyan glow — matches macOS System Settings / Sidecar icons.
    bg = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    bpx = bg.load()
    for y in range(size):
        ty = y / float(size - 1)
        r = int(58 * (1.0 - ty) + 27 * ty)
        g = int(60 * (1.0 - ty) + 28 * ty)
        b = int(66 * (1.0 - ty) + 33 * ty)
        for x in range(size):
            bpx[x, y] = (r, g, b, 255)

    mask = squircle_mask(size)
    icon = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    icon.paste(bg, (0, 0), mask)

    # Subtle 1-unit top specular rim
    inner_mask = squircle_mask(size, pad=0.064)
    rim_alpha = Image.new("L", (size, size), 0)
    mp, ip, ap = mask.load(), inner_mask.load(), rim_alpha.load()
    for y in range(size):
        for x in range(size):
            v = max(0, mp[x, y] - ip[x, y])
            if v:
                ap[x, y] = int(v * (0.28 if y < size * 0.5 else 0.10))
    white = Image.new("RGBA", (size, size), (255, 255, 255, 255))
    icon = Image.alpha_composite(
        icon, Image.composite(white, Image.new("RGBA", (size, size), (0, 0, 0, 0)), rim_alpha)
    )

    glyph = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glyph)

    # Primary Desktop Monitor (left-center, crisp silver-white anodized bezel)
    lx0, ly0, lx1, ly1 = int(size * 0.145), int(size * 0.255), int(size * 0.655), int(size * 0.615)
    gd.rounded_rectangle([lx0, ly0, lx1, ly1], radius=int(size * 0.036), fill=(242, 242, 247, 255))
    pad_l = int(size * 0.028)
    gd.rounded_rectangle(
        [lx0 + pad_l, ly0 + pad_l, lx1 - pad_l, ly1 - pad_l],
        radius=int(size * 0.018),
        fill=(38, 41, 48, 255),
    )
    # Subtle macOS menu bar strip on primary screen
    gd.rounded_rectangle(
        [lx0 + pad_l, ly0 + pad_l, lx1 - pad_l, ly0 + pad_l + int(size * 0.026)],
        radius=int(size * 0.008),
        fill=(228, 230, 236, 220),
    )
    # Minimalist monitor neck & stand
    cx_l = (lx0 + lx1) // 2
    gd.rectangle([cx_l - int(size * 0.038), ly1, cx_l + int(size * 0.038), ly1 + int(size * 0.062)], fill=(212, 214, 220, 255))
    gd.rounded_rectangle(
        [cx_l - int(size * 0.115), ly1 + int(size * 0.056), cx_l + int(size * 0.115), ly1 + int(size * 0.088)],
        radius=int(size * 0.016),
        fill=(232, 234, 240, 255),
    )

    # Extended Secondary Display (right, overlapping cleanly — landscape tablet with crisp Apple Blue screen)
    rx0, ry0, rx1, ry1 = int(size * 0.455), int(size * 0.425), int(size * 0.875), int(size * 0.755)
    # Clean dark separation rim so secondary bezel reads crisply against primary
    gd.rounded_rectangle([rx0 - 12, ry0 - 12, rx1 + 12, ry1 + 12], radius=int(size * 0.048), fill=(27, 28, 33, 255))
    gd.rounded_rectangle([rx0, ry0, rx1, ry1], radius=int(size * 0.036), fill=(248, 248, 252, 255))
    pad_r = int(size * 0.026)
    gd.rounded_rectangle(
        [rx0 + pad_r, ry0 + pad_r, rx1 - pad_r, ry1 - pad_r],
        radius=int(size * 0.018),
        fill=(10, 132, 255, 255),
    )
    # Crisp pre-blended lighter sky tint inner card (no alpha-overwrite artifacts!)
    gd.rounded_rectangle(
        [rx0 + pad_r + int(size * 0.036), ry0 + pad_r + int(size * 0.038),
         rx1 - pad_r - int(size * 0.036), ry1 - pad_r - int(size * 0.038)],
        radius=int(size * 0.014),
        fill=(72, 166, 255, 255),
    )
    # Minimalist top bar inside secondary card
    gd.rounded_rectangle(
        [rx0 + pad_r + int(size * 0.036), ry0 + pad_r + int(size * 0.038),
         rx1 - pad_r - int(size * 0.036), ry0 + pad_r + int(size * 0.072)],
        radius=int(size * 0.010),
        fill=(145, 206, 255, 255),
    )

    # Grounded soft shadow
    sh = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    sh_alpha = glyph.split()[3].filter(ImageFilter.GaussianBlur(radius=int(size * 0.022)))
    sh.paste((0, 0, 0, 115), (0, int(size * 0.020)), sh_alpha)
    icon = Image.alpha_composite(icon, sh)
    icon = Image.alpha_composite(icon, glyph)
    return icon


def save_ico(master, path):
    sizes = [16, 24, 32, 48, 64, 128, 256]
    pngs = []
    for s in sizes:
        im = master.resize((s, s), Image.Resampling.LANCZOS)
        buf = io.BytesIO()
        im.save(buf, format="PNG", optimize=True)
        pngs.append((s, buf.getvalue()))
    header = struct.pack("<HHH", 0, 1, len(pngs))
    offset = 6 + 16 * len(pngs)
    entries = []
    for s, data in pngs:
        b = 0 if s >= 256 else s
        entries.append(struct.pack("<BBBBHHII", b, b, 0, 0, 1, 32, len(data), offset))
        offset += len(data)
    with open(path, "wb") as f:
        f.write(header)
        for e in entries:
            f.write(e)
        for _, data in pngs:
            f.write(data)


if __name__ == "__main__":
    m = render_master(1024)
    m.resize((192, 192), Image.Resampling.LANCZOS).save(os.path.join(OUT, "icon-192.png"), optimize=True)
    m.resize((512, 512), Image.Resampling.LANCZOS).save(os.path.join(OUT, "icon-512.png"), optimize=True)
    save_ico(m, os.path.join(OUT, "secondscreen.ico"))
    for fn in ("icon-192.png", "icon-512.png", "secondscreen.ico"):
        p = os.path.join(OUT, fn)
        print(f"{fn}: {os.path.getsize(p):,} bytes")
