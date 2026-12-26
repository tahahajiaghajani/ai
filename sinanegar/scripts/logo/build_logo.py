"""Vectorises the Sinanegar calligraphic logo and derives the pen path used by the «written by a reed pen» effect.

usage: python -I build_logo.py <logo.jpg> <out dir>

Outputs (coordinates in a 1000-unit wide space):
  logo.json   { w, h, comps: [{ d, box, strokes: [{ t0, t1, pts: [x, y, r, …] }] }] }
  logo.svg    the logo, fill = currentColor
  debug.png   skeleton + stroke order, for a look
"""
import json
import math
import sys
from collections import defaultdict

import cv2
import numpy as np
import potrace
from PIL import Image, ImageDraw
from scipy import ndimage as ndi
from skimage.morphology import skeletonize

SRC, OUT = sys.argv[1], sys.argv[2]
UNIT_W = 1000.0  # output coordinate width
UP = 1  # traced at the scan's own size (twice the size only doubles the path data: the edge wobble is the paper's, not the pen's)

gray = np.asarray(Image.open(SRC).convert("L")).astype(np.float32)
H0, W0 = gray.shape
INK = float(np.percentile(gray[gray < 120], 50))  # the ink's own grey
alpha = np.clip((255.0 - gray) / (255.0 - INK), 0, 1)
alpha = cv2.GaussianBlur(alpha, (0, 0), 1.3)
big = cv2.resize(alpha, (W0 * UP, H0 * UP), interpolation=cv2.INTER_CUBIC)
mask = (big > 0.5).astype(np.uint8)

# specks of the scan go
n, lab, stats, _ = cv2.connectedComponentsWithStats(mask, connectivity=8)
keep = [i for i in range(1, n) if stats[i][4] >= 1000 * UP * UP]
clean = np.isin(lab, keep).astype(np.uint8)
# close pinholes inside the ink
clean = ndi.binary_fill_holes(clean, structure=np.ones((3, 3))).astype(np.uint8) if False else clean
n, lab, stats, cents = cv2.connectedComponentsWithStats(clean, connectivity=8)
ids = list(range(1, n))
print("components:", len(ids))

# ---- the frame: a tight box with a margin, scaled to UNIT_W ----
ys, xs = np.nonzero(clean)
x0, x1, y0, y1 = xs.min(), xs.max() + 1, ys.min(), ys.max() + 1
PAD = 0.035 * (x1 - x0)
fx0, fy0 = x0 - PAD, y0 - PAD
S = UNIT_W / ((x1 - x0) + 2 * PAD)  # big px -> units
UNIT_H = ((y1 - y0) + 2 * PAD) * S


def U(x, y):
    return ((x - fx0) * S, (y - fy0) * S)


def fmt(v):
    s = f"{v:.1f}"
    return s[:-2] if s.endswith(".0") else s


# ---- outlines (potrace), one path per component ----
bm = potrace.Bitmap(clean == 0)  # the port reads False as ink
plist = bm.trace(turdsize=50, turnpolicy=potrace.POTRACE_TURNPOLICY_MINORITY, alphamax=1.0, opticurve=True, opttolerance=1.6)
comp_d = defaultdict(list)
dil = ndi.grey_dilation(lab, size=(5, 5))  # the label next to a boundary point


def label_at(x, y):
    xi, yi = int(round(min(max(x, 0), clean.shape[1] - 1))), int(round(min(max(y, 0), clean.shape[0] - 1)))
    return int(dil[yi, xi])


for curve in plist:
    sx, sy = curve.start_point.x, curve.start_point.y
    parts = [f"M{fmt(U(sx, sy)[0])} {fmt(U(sx, sy)[1])}"]
    votes = defaultdict(int)
    votes[label_at(sx, sy)] += 1
    for seg in curve.segments:
        if seg.is_corner:
            c, e = U(seg.c.x, seg.c.y), U(seg.end_point.x, seg.end_point.y)
            parts.append(f"L{fmt(c[0])} {fmt(c[1])}L{fmt(e[0])} {fmt(e[1])}")
        else:
            a, b, e = U(seg.c1.x, seg.c1.y), U(seg.c2.x, seg.c2.y), U(seg.end_point.x, seg.end_point.y)
            parts.append(f"C{fmt(a[0])} {fmt(a[1])} {fmt(b[0])} {fmt(b[1])} {fmt(e[0])} {fmt(e[1])}")
        votes[label_at(seg.end_point.x, seg.end_point.y)] += 1
    votes.pop(0, None)
    owner = max(votes, key=votes.get)
    comp_d[owner].append("".join(parts) + "Z")

# ---- skeleton and pen strokes, per component (at the bitmap's own size: half of `clean`) ----
small = cv2.resize(clean, (W0, H0), interpolation=cv2.INTER_AREA)
small = (small > 0).astype(np.uint8)
lab_s = cv2.resize(lab.astype(np.float32), (W0, H0), interpolation=cv2.INTER_NEAREST).astype(np.int32)
SS = S * UP  # small px -> units
NB = [(-1, -1), (-1, 0), (-1, 1), (0, -1), (0, 1), (1, -1), (1, 0), (1, 1)]


def us(p):
    return ((p[1] * UP - fx0) * S, (p[0] * UP - fy0) * S)


def strokes_of(cid):
    m = (lab_s == cid) & (small > 0)
    if m.sum() < 30:
        return []
    dist = ndi.distance_transform_edt(m)
    sk = skeletonize(m)
    pts = set(map(tuple, np.argwhere(sk)))
    if not pts:
        return []

    def nbrs(p):
        out = []
        for dy, dx in NB:
            q = (p[0] + dy, p[1] + dx)
            if q in pts:
                out.append(q)
        return out

    # prune spurs: end branches shorter than the stroke is thick where they leave
    for _ in range(6):
        deg = {p: len(nbrs(p)) for p in pts}
        ends = [p for p in pts if deg[p] == 1]
        removed = False
        if len(ends) <= 2:
            break
        for e in ends:
            chain = [e]
            prev, cur = None, e
            while True:
                nx = [q for q in nbrs(cur) if q != prev and q not in chain]
                if len(nbrs(cur)) >= 3 and cur != e:
                    break
                if not nx:
                    break
                prev, cur = cur, nx[0]
                chain.append(cur)
                if len(chain) > 4000:
                    break
            if len(nbrs(cur)) >= 3 and len(chain) - 1 < 1.35 * dist[cur] + 4:
                for q in chain[:-1]:
                    pts.discard(q)
                removed = True
        if not removed:
            break

    deg = {p: len(nbrs(p)) for p in pts}
    nodes = {p for p in pts if deg[p] != 2}
    if not nodes:  # a closed ring
        nodes = {next(iter(pts))}
    # segments between nodes
    segs = []
    seen = set()
    for a in nodes:
        for b in nbrs(a):
            if (a, b) in seen:
                continue
            chain = [a, b]
            seen.add((a, b))
            prev, cur = a, b
            while cur not in nodes:
                nx = [q for q in nbrs(cur) if q != prev]
                # prefer 4-neighbours first so diagonal shortcuts are not doubled
                nx.sort(key=lambda q: abs(q[0] - cur[0]) + abs(q[1] - cur[1]))
                nx = [q for q in nx if q not in chain[-3:]]
                if not nx:
                    break
                prev, cur = cur, nx[0]
                chain.append(cur)
            seen.add((cur, chain[-2]))
            segs.append(chain)
    # merge duplicate tiny segments between adjacent junction pixels
    uniq = {}
    for c in segs:
        key = tuple(sorted([c[0], c[-1]])) + (len(c),)
        uniq.setdefault(key, c)
    segs = list(uniq.values())

    def seg_len(c):
        return sum(math.hypot(c[i + 1][0] - c[i][0], c[i + 1][1] - c[i][1]) for i in range(len(c) - 1))

    at = defaultdict(list)  # node -> [(segment index, forward?)]
    for i, c in enumerate(segs):
        at[c[0]].append((i, True))
        at[c[-1]].append((i, False))

    def pref(p):  # a pen starts at the right and at the top
        return p[1] - 0.9 * p[0]

    used = [False] * len(segs)
    out = []
    order_time = {}

    def tangent(chain, tail=True, k=14):
        a = chain[-min(k, len(chain))] if tail else chain[min(k, len(chain)) - 1]
        b = chain[-1] if tail else chain[0]
        v = (b[0] - a[0], b[1] - a[1]) if tail else (a[0] - b[0], a[1] - b[1])
        n_ = math.hypot(*v) or 1
        return (v[0] / n_, v[1] / n_)

    while not all(used):
        cands = [p for p in at if any(not used[i] for i, _ in at[p])]
        free_ends = [p for p in cands if len(at[p]) == 1]
        if not out and free_ends:
            start = max(free_ends, key=pref)
        elif free_ends:
            start = max(free_ends, key=pref)
        else:
            start = max(cands, key=lambda p: (-order_time.get(p, 1e9), pref(p)))
        path = [start]
        cur = start
        direction = None
        while True:
            options = [(i, f) for i, f in at[cur] if not used[i]]
            if not options:
                break
            if direction is None:
                i, f = max(options, key=lambda o: seg_len(segs[o[0]]))
            else:

                def score(o):
                    c = segs[o[0]] if o[1] else segs[o[0]][::-1]
                    t = tangent(c, tail=False)
                    return direction[0] * t[0] + direction[1] * t[1]

                i, f = max(options, key=score)
                # a sharp turn back ends the stroke (the pen lifts) unless nothing else is left here
                if score((i, f)) < -0.2 and len(path) > 40:
                    break
            used[i] = True
            c = segs[i] if f else segs[i][::-1]
            path.extend(c[1:])
            cur = c[-1]
            direction = tangent(path, tail=True)
            order_time.setdefault(cur, len(out))
        if len(path) >= 2:
            out.append(path)

    def pref_px(p):
        return p[1] - 0.9 * p[0]

    res = []
    for pi, path in enumerate(out):
        rad0 = np.array([dist[p] for p in path])
        plen = sum(math.hypot(path[i + 1][0] - path[i][0], path[i + 1][1] - path[i][1]) for i in range(len(path) - 1))
        # crumbs left at junctions and blunt ends are covered by their neighbours
        if pi > 0 and plen < max(2.6 * float(rad0.mean()), 14):
            continue
        if pref_px(path[-1]) > pref_px(path[0]) + 6:
            path = path[::-1]
        arr = np.array(path, dtype=np.float64)
        rad = np.array([dist[p] for p in path])
        # extend both ends by about the local half-width so the nib covers the stroke's cut ends
        def extend(a, r, head):
            k = min(10, len(a) - 1)
            v = a[0] - a[k] if head else a[-1] - a[-1 - k]
            nv = np.hypot(*v) or 1
            steps = max(1, int(r * 0.85))
            return [(a[0] if head else a[-1]) + v / nv * (j + 1) for j in range(steps)]

        head = extend(arr, rad[0], True)[::-1]
        tail = extend(arr, rad[-1], False)
        rad = np.concatenate([np.full(len(head), rad[0]), rad, np.full(len(tail), rad[-1])])
        arr = np.vstack([np.array(head).reshape(-1, 2), arr, np.array(tail).reshape(-1, 2)])
        k = 9
        ker = np.ones(k) / k
        pad = np.pad(arr, ((k // 2, k // 2), (0, 0)), mode="edge")
        sm = np.stack([np.convolve(pad[:, 0], ker, mode="valid"), np.convolve(pad[:, 1], ker, mode="valid")], 1)
        rp = np.pad(rad, (k // 2, k // 2), mode="edge")
        rs = np.convolve(rp, ker, mode="valid")
        d = np.concatenate([[0], np.cumsum(np.hypot(*(np.diff(sm, axis=0).T)))])
        total = d[-1]
        if total < 1:
            continue
        step = 9.0
        m_ = max(2, int(total / step) + 1)
        t = np.linspace(0, total, m_)
        yy = np.interp(t, d, sm[:, 0])
        xx = np.interp(t, d, sm[:, 1])
        rr = np.interp(t, d, rs)
        res.append({"len": float(total * SS), "pts": [(us((y, x))[0], us((y, x))[1], r * SS) for y, x, r in zip(yy, xx, rr)]})
    return res


def dab_of(cid):
    """A dot is one dab of the nib: a short stroke along its long axis, as wide as the dot."""
    m = (lab_s == cid) & (small > 0)
    dist = ndi.distance_transform_edt(m)
    yx = np.argwhere(m).astype(np.float64)
    c = yx.mean(0)
    cov = np.cov((yx - c).T)
    w, v = np.linalg.eigh(cov)
    axis = v[:, np.argmax(w)]
    proj = (yx - c) @ axis
    r = float(dist.max())
    half = max(1.0, (proj.max() - proj.min()) / 2 - r * 0.9)
    a, b = c + axis * half, c - axis * half
    if (b[1] - 0.9 * b[0]) > (a[1] - 0.9 * a[0]):
        a, b = b, a
    n_ = max(2, int(2 * half / 6) + 1)
    pts = [a + (b - a) * i / (n_ - 1) for i in range(n_)]
    return [{"len": float(2 * half * SS), "pts": [(us((p[0], p[1]))[0], us((p[0], p[1]))[1], r * 1.04 * SS) for p in pts]}]


comps = []
for cid in ids:
    x, y, w, h, a = stats[cid]
    bx0, by0 = U(x, y)
    bx1, by1 = U(x + w, y + h)
    bw, bh = bx1 - bx0, by1 - by0
    area = a * S * S
    fill = area / (bw * bh)
    mark = max(bw, bh) < 0.16 * UNIT_W and fill > 0.3  # dots and the like
    dot = mark and fill > 0.45 and max(bw, bh) < 0.08 * UNIT_W
    comps.append({"id": cid, "d": "".join(comp_d[cid]), "box": [bx0, by0, bx1, by1], "area": area, "mark": mark, "dot": dot, "cx": (bx0 + bx1) / 2, "cy": (by0 + by1) / 2})
for c in comps:
    c["strokes"] = dab_of(c["id"]) if c["dot"] else strokes_of(c["id"])
    if not c["strokes"]:
        c["strokes"] = dab_of(c["id"])

# ---- writing order ----
# The large word first, from the right, its marks after its letters; then the small word «انتشارات» the same way.
main = max(comps, key=lambda c: c["area"])
mx0, my0, mx1, my1 = main["box"]
bigs = sorted(comps, key=lambda c: -c["area"])
word2_body = [c for c in bigs if c is not main and not c["mark"] and c["cx"] > 0.5 * UNIT_W and c["cy"] < my1][0]
wx0, wy0, wx1, wy1 = word2_body["box"]
word2 = [c for c in comps if c is not main and wx0 - 0.02 * UNIT_W <= c["cx"] <= wx1 + 0.12 * UNIT_W and wy0 - 0.12 * UNIT_W <= c["cy"] <= wy1 + 0.02 * UNIT_W]
word1 = [c for c in comps if c not in word2]


def order(group):
    bodies = sorted([c for c in group if not c["mark"]], key=lambda c: (0 if c is main else 1, -c["box"][2]))
    marks = sorted([c for c in group if c["mark"]], key=lambda c: -c["cx"])
    return bodies + marks


seq = order(word1) + order(word2)

# ---- timing: a stroke takes length^0.8, a lift takes a little; normalised to 0..1 ----
t = 0.0
for ci, c in enumerate(seq):
    for si, s in enumerate(c["strokes"]):
        if ci or si:
            t += 0.9  # the pen lifts and lands
        dur = max(0.55, (s["len"] / 100.0) ** 0.8)
        s["t0"], s["t1"] = t, t + dur
        t += dur
TOTAL = t
for c in seq:
    for s in c["strokes"]:
        s["t0"] = round(s["t0"] / TOTAL, 4)
        s["t1"] = round(s["t1"] / TOTAL, 4)

doc = {
    "w": round(UNIT_W),
    "h": round(UNIT_H),
    "comps": [
        {
            "d": c["d"],
            "box": [round(v, 1) for v in c["box"]],
            "strokes": [{"t0": s["t0"], "t1": s["t1"], "pts": [int(round(v)) for p in s["pts"] for v in p]} for s in c["strokes"]],
        }
        for c in seq
    ],
}
json.dump(doc, open(f"{OUT}/logo.json", "w"), separators=(",", ":"))
svg = f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {doc["w"]} {doc["h"]}" fill="currentColor"><title>انتشارات سینانگار</title><path fill-rule="evenodd" d="{"".join(c["d"] for c in seq)}"/></svg>'
open(f"{OUT}/logo.svg", "w").write(svg)
print("size", doc["w"], doc["h"], "json bytes", len(json.dumps(doc, separators=(",", ":"))), "svg bytes", len(svg))
for i, c in enumerate(seq):
    print(i, "box", [round(v) for v in c["box"]], "strokes", [(s["t0"], s["t1"], len(s["pts"]) // 3) for s in doc["comps"][i]["strokes"]])

# ---- a picture of the result ----
K = 1.6
img = Image.new("RGB", (int(doc["w"] * K), int(doc["h"] * K)), "white")
d = ImageDraw.Draw(img)
small_rgb = cv2.resize((1 - clean) * 255, (int((clean.shape[1]) * S * K), int(clean.shape[0] * S * K)), interpolation=cv2.INTER_AREA)
base = Image.fromarray(np.clip(200 + small_rgb.astype(np.int32) * 55 // 255, 0, 255).astype(np.uint8)).convert("RGB")
img.paste(base, (int(-fx0 * S * K), int(-fy0 * S * K)))
d = ImageDraw.Draw(img)
cols = [(230, 60, 60), (30, 120, 230), (30, 170, 80), (230, 140, 20), (160, 60, 220), (20, 180, 180)]
k = 0
for c in doc["comps"]:
    for s in c["strokes"]:
        p = s["pts"]
        xy = [(p[i] * K, p[i + 1] * K) for i in range(0, len(p), 3)]
        col = cols[k % len(cols)]
        d.line(xy, fill=col, width=3)
        d.ellipse([xy[0][0] - 7, xy[0][1] - 7, xy[0][0] + 7, xy[0][1] + 7], outline=col, width=3)
        d.text((xy[0][0] + 9, xy[0][1] - 16), str(k), fill=(0, 0, 0))
        k += 1
img.save(f"{OUT}/debug.png")
