#!/usr/bin/env python3
"""The raster icons of Raval's mark (branding/mark.svg), made with Pillow alone:

  packaging/windows/raval.ico   raval.exe (ApplicationIcon) and the installer (SetupIconFile): 16, 24, 32, 48, 64, 128, 256
  web/public/favicon.ico        the browser's tab where favicon.svg is not taken: 16, 32, 48

The mark's two paths (the tile in the brand's gradient, the white «و») are filled at 16 times the size and averaged down.
At 16-48 px the «و» moves by less than a pixel so that its loop's edges fall on whole pixels (crisp in a tab, a taskbar
or a file list); the master itself is never changed. Frames below 256 px are 32-bit bitmaps with alpha, 256 px is PNG,
as in Windows' own icons (the C# compiler, Inno Setup and Explorer all read both). Every file is read back and checked.

    pip install pillow
    python3 raval/branding/icons.py
"""
import io
import math
import os
import re
import struct
import sys

from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
RAVAL = os.path.dirname(HERE)
OUTPUTS = {
    os.path.join(RAVAL, "packaging", "windows", "raval.ico"): (16, 24, 32, 48, 64, 128, 256),
    os.path.join(RAVAL, "web", "public", "favicon.ico"): (16, 32, 48),
}
SUPERSAMPLE = 16
FITTED = 48  # sizes up to this one get the loop on whole pixels


def read_mark(path):
    svg = open(path, encoding="utf-8").read()
    tile = re.search(r'<path fill="url\(#raval-g\)" d="([^"]+)"', svg).group(1)
    glyph = re.search(r'<path fill="#fff" d="([^"]+)"', svg).group(1)
    grad = re.search(r'<linearGradient id="raval-g" x1="([\d.]+)" y1="([\d.]+)" x2="([\d.]+)" y2="([\d.]+)"', svg)
    stops = re.findall(r'stop-color="#([0-9a-fA-F]{6})"', svg)
    assert grad and len(stops) == 2, "mark.svg: one linear gradient of two stops expected"
    colours = [tuple(int(s[i:i + 2], 16) for i in (0, 2, 4)) for s in stops]
    return parse_path(tile), parse_path(glyph), tuple(float(v) for v in grad.groups()), colours


def parse_path(d):
    """SVG path data (M L H V C Q Z, absolute and relative) -> subpaths as lists of points, curves flattened."""
    tokens = re.findall(r"[MmLlHhVvCcQqZz]|-?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?", d)
    subpaths, points = [], []
    x = y = sx = sy = 0.0
    i, cmd = 0, None
    def num():
        nonlocal i
        v = float(tokens[i]); i += 1
        return v
    while i < len(tokens):
        if tokens[i].isalpha():
            cmd = tokens[i]; i += 1
            if cmd in "Zz":
                if points:
                    subpaths.append(points)
                points, x, y = [], sx, sy
                continue
        rel = cmd.islower()
        c = cmd.upper()
        if c == "M":
            if points:
                subpaths.append(points)
            x, y = (x + num(), y + num()) if rel else (num(), num())
            sx, sy, points = x, y, [(x, y)]
            cmd = "l" if rel else "L"  # coordinates after a moveto are lines
        elif c == "L":
            x, y = (x + num(), y + num()) if rel else (num(), num())
            points.append((x, y))
        elif c == "H":
            x = x + num() if rel else num()
            points.append((x, y))
        elif c == "V":
            y = y + num() if rel else num()
            points.append((x, y))
        elif c in "CQ":
            n = 3 if c == "C" else 2
            ctrl = []
            for _ in range(n):
                px, py = num(), num()
                ctrl.append((x + px, y + py) if rel else (px, py))
            p0 = (x, y)
            for k in range(1, 65):
                t = k / 64
                if c == "C":
                    (x1, y1), (x2, y2), (x3, y3) = ctrl
                    a, b, cc, e = (1 - t) ** 3, 3 * (1 - t) ** 2 * t, 3 * (1 - t) * t * t, t ** 3
                    points.append((a * p0[0] + b * x1 + cc * x2 + e * x3, a * p0[1] + b * y1 + cc * y2 + e * y3))
                else:
                    (x1, y1), (x2, y2) = ctrl
                    a, b, e = (1 - t) ** 2, 2 * (1 - t) * t, t * t
                    points.append((a * p0[0] + b * x1 + e * x2, a * p0[1] + b * y1 + e * y2))
            x, y = ctrl[-1]
        else:
            raise ValueError(f"path command {cmd} is not supported")
    if points:
        subpaths.append(points)
    return subpaths


def area(points):
    return sum(x0 * y1 - x1 * y0 for (x0, y0), (x1, y1) in zip(points, points[1:] + points[:1])) / 2


def coverage(subpaths, size, dx=0.0, dy=0.0):
    """How much of each pixel the shape covers (0-255); subpaths turning against the first one are holes."""
    big = size * SUPERSAMPLE
    s = big / 64.0
    mask = Image.new("L", (big, big), 0)
    draw = ImageDraw.Draw(mask)
    outer = math.copysign(1, area(subpaths[0]))
    for fill_holes in (False, True):
        for sp in subpaths:
            hole = math.copysign(1, area(sp)) != outer
            if hole == fill_holes:
                draw.polygon([((px + dx) * s, (py + dy) * s) for px, py in sp], fill=0 if hole else 255)
    return mask.reduce(SUPERSAMPLE)


def fit(glyph, size):
    """The shift (in the mark's 64 units) that puts the loop's right and top edges on whole pixels: the nearest pixel
    across, the one above down (the master sets the «و» a little low; a pixel's rounding never lowers it further)."""
    if size > FITTED:
        return 0.0, 0.0
    s = size / 64.0
    right = max(px for px, _ in glyph[0]) * s
    top = min(py for _, py in glyph[0]) * s
    return (round(right) - right) / s, (math.floor(top + 1e-6) - top) / s


def frame(tile, glyph, grad, colours, size):
    x1, y1, x2, y2 = grad
    (r1, g1, b1), (r2, g2, b2) = colours
    gx, gy = x2 - x1, y2 - y1
    norm = gx * gx + gy * gy
    paint = Image.new("RGB", (size, size))
    px = paint.load()
    for j in range(size):
        for i in range(size):
            u, v = (i + 0.5) * 64 / size, (j + 0.5) * 64 / size
            t = min(1.0, max(0.0, ((u - x1) * gx + (v - y1) * gy) / norm))
            px[i, j] = (round(r1 + (r2 - r1) * t), round(g1 + (g2 - g1) * t), round(b1 + (b2 - b1) * t))
    dx, dy = fit(glyph, size)
    white = Image.new("RGB", (size, size), (255, 255, 255))
    out = Image.composite(white, paint, coverage(glyph, size, dx, dy))
    out.putalpha(coverage(tile, size))
    return out


def dib(im):
    """A 32-bit icon bitmap: BITMAPINFOHEADER (height doubled for the mask), BGRA rows bottom-up, the AND mask."""
    w, h = im.size
    mask_row = (w + 31) // 32 * 4
    rows, mask = [], []
    for y in range(h - 1, -1, -1):
        row = bytearray()
        bits = bytearray(mask_row)
        for x in range(w):
            r, g, b, a = im.getpixel((x, y))
            row += bytes((b, g, r, a))
            if a == 0:
                bits[x // 8] |= 0x80 >> (x % 8)
        rows.append(bytes(row))
        mask.append(bytes(bits))
    header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, w * h * 4 + mask_row * h, 0, 0, 0, 0)
    return header + b"".join(rows) + b"".join(mask)


def ico(frames):
    """ICONDIR, one ICONDIRENTRY per frame (256 is written as 0), then the images."""
    images = []
    for im in frames:
        if im.width >= 256:
            buf = io.BytesIO()
            im.save(buf, "PNG", optimize=True)
            images.append(buf.getvalue())
        else:
            images.append(dib(im))
    out = struct.pack("<HHH", 0, 1, len(frames))
    offset = 6 + 16 * len(frames)
    for im, data in zip(frames, images):
        out += struct.pack("<BBBBHHII", im.width % 256, im.height % 256, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    return out + b"".join(images)


def check(path, frames):
    """Read the file back with Pillow: every size there, each frame as made."""
    with Image.open(path) as im:
        assert im.format == "ICO", path
        sizes = sorted(im.info["sizes"])
        assert sizes == sorted((f.width, f.height) for f in frames), (path, sizes)
        for f in frames:
            got = im.ico.getimage((f.width, f.height)).convert("RGBA")
            assert got.size == f.size, (path, got.size)
            assert got.tobytes() == f.tobytes(), (path, f.size)
    return sizes


def main():
    tile, glyph, grad, colours = read_mark(os.path.join(HERE, "mark.svg"))
    made = {}
    for path, sizes in OUTPUTS.items():
        frames = [made.setdefault(s, frame(tile, glyph, grad, colours, s)) for s in sizes]
        with open(path, "wb") as f:
            f.write(ico(frames))
        sizes = check(path, frames)
        print(f"{os.path.relpath(path, RAVAL)}: {os.path.getsize(path)} bytes, {', '.join(str(w) for w, _ in sizes)} px")
    if len(sys.argv) > 1:  # a contact sheet of the frames, for a look
        sheet = Image.new("RGBA", (sum(made) + 10 * len(made), 256), (244, 246, 251, 255))
        x = 0
        for s in sorted(made):
            sheet.alpha_composite(made[s], (x, 0))
            x += s + 10
        sheet.save(sys.argv[1])


if __name__ == "__main__":
    main()
