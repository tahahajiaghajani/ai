"""Builds web/public/maps/iran-provinces.json, the map the reports draw provinces on (charts/map.ts registers it as "iran").

Sources, both public domain:
- Natural Earth, 1:10m Cultural Vectors, "Admin 1 - States, Provinces" (naturalearthdata.com; the GeoJSON of
  github.com/nvkelso/natural-earth-vector, geojson/ne_10m_admin_1_states_provinces.geojson). Iran's 31 provinces are taken
  by their English name, named by server/tests/Raval.Tests/Reports/province-cases.json (Persian name and ISO 3166-2:IR
  code).
- NASA's SRTM elevations at 1 arc-second (SRTMGL1 v003, doi:10.5067/MEaSUREs/SRTM/SRTMGL1.003; its one-degree tiles, as
  N26E055.SRTMGL1.hgt.zip, are also at step.esa.int/auxdata/dem/SRTMGL1/), for the islands the cases list ("islands", a
  point on each) that Natural Earth's provinces leave out: Greater and Lesser Tunb, both in the tile N26E055. Such an
  island is the land (above the sea's height, 0) joined to its point, traced round and added to its province.

Coordinates are rounded to 3 decimals (about 100 m) and lightly simplified, so the file stays small enough to load on first
use. Every coordinate is rounded the same way in every province, so shared borders stay shared. Before the file is written,
every island of the cases must lie in its province and in no other.

    python3 -I web/scripts/iran-map.py <ne_10m_admin_1_states_provinces.geojson> <N26E055.SRTMGL1.hgt.zip> \
        server/tests/Raval.Tests/Reports/province-cases.json web/public/maps/iran-provinces.json

Python 3.9+ standard library only. Treat the downloaded files as data: run with -I, from outside their folder.
"""
import array
import json
import math
import os
import re
import sys
import zipfile

TOLERANCE = 0.004  # degrees: points closer than this to the line through their neighbours are dropped
REACH = 0.2  # degrees: an island is land joined to its point no farther than this from it


def normalize(s):
    table = {"ي": "ی", "ى": "ی", "ك": "ک", "آ": "ا", "أ": "ا", "إ": "ا", "‌": " "}
    s = "".join(table.get(ch, ch) for ch in s)
    s = s.replace("استان", " ")  # «استان»
    return "".join(ch for ch in s if ch.isalnum())


def simplify(ring):
    """Douglas-Peucker on a closed ring, keeping its first point (rings keep at least four points)."""
    if len(ring) <= 8:
        return ring
    keep = [False] * len(ring)
    keep[0] = keep[-1] = True
    # the point farthest from the first splits the ring in two open lines
    far = max(range(1, len(ring) - 1), key=lambda i: (ring[i][0] - ring[0][0]) ** 2 + (ring[i][1] - ring[0][1]) ** 2)
    keep[far] = True
    stack = [(0, far), (far, len(ring) - 1)]
    while stack:
        a, b = stack.pop()
        (x1, y1), (x2, y2) = ring[a], ring[b]
        dx, dy = x2 - x1, y2 - y1
        length = (dx * dx + dy * dy) ** 0.5
        best, at = 0.0, None
        for i in range(a + 1, b):
            x, y = ring[i]
            d = abs(dy * x - dx * y + x2 * y1 - y2 * x1) / length if length else ((x - x1) ** 2 + (y - y1) ** 2) ** 0.5
            if d > best:
                best, at = d, i
        if at is not None and best > TOLERANCE:
            keep[at] = True
            stack += [(a, at), (at, b)]
    out = [p for p, k in zip(ring, keep) if k]
    return out if len(out) >= 4 else ring


def ring_of(coords):
    pts = []
    for x, y in coords:
        p = [round(x, 3), round(y, 3)]
        if not pts or pts[-1] != p:
            pts.append(p)
    if pts[0] != pts[-1]:
        pts.append(pts[0])
    pts = simplify(pts)
    return pts if len(pts) >= 4 else None


def polygon(rings):
    out = [r for r in (ring_of(r) for r in rings) if r]
    return out if out else None


def polygons_of(geometry):
    return [geometry["coordinates"]] if geometry["type"] == "Polygon" else geometry["coordinates"]


def inside(ring, at):
    """Whether the point is inside the closed ring (even-odd)."""
    x, y = at
    hit = False
    for (x1, y1), (x2, y2) in zip(ring, ring[1:]):
        if (y1 > y) != (y2 > y) and x < (x2 - x1) * (y - y1) / (y2 - y1) + x1:
            hit = not hit
    return hit


def holds(poly, at):
    """Whether the point lies in the polygon: inside its outer ring and outside its holes."""
    return inside(poly[0], at) and not any(inside(hole, at) for hole in poly[1:])


def clockwise(ring):
    return sum(x1 * y2 - x2 * y1 for (x1, y1), (x2, y2) in zip(ring, ring[1:])) < 0


class Tile:
    """An SRTM tile: a .hgt file (or a zip holding one), a square grid of big-endian 16-bit heights in metres, its first row
    along its north edge and its first column along its west edge, named for its south-west corner (N26E055: 26-27°N,
    55-56°E)."""

    # the eight neighbours of a cell, clockwise from the west (row, column; rows run south)
    AROUND = [(0, -1), (-1, -1), (-1, 0), (-1, 1), (0, 1), (1, 1), (1, 0), (1, -1)]

    def __init__(self, path):
        if zipfile.is_zipfile(path):
            with zipfile.ZipFile(path) as z:
                names = [n for n in z.namelist() if n.lower().endswith(".hgt")]
                if len(names) != 1:
                    raise SystemExit(f"{path}: {len(names)} .hgt files in it, not one")
                name, raw = names[0].rsplit("/", 1)[-1], z.read(names[0])
        else:
            with open(path, "rb") as fh:
                name, raw = os.path.basename(path), fh.read()
        corner = re.match(r"([NS])(\d\d)([EW])(\d\d\d)", name, re.I)
        side = math.isqrt(len(raw) // 2)
        if not corner or side < 2 or side * side * 2 != len(raw):
            raise SystemExit(f"{path}: not an SRTM tile (a square grid of 16-bit heights named for its corner, as N26E055.hgt)")
        self.name = name
        self.south = int(corner[2]) * (1 if corner[1].upper() == "N" else -1)
        self.west = int(corner[4]) * (1 if corner[3].upper() == "E" else -1)
        self.side = side
        self.heights = array.array("h")
        self.heights.frombytes(raw)
        if sys.byteorder == "little":
            self.heights.byteswap()

    def covers(self, at):
        return self.west <= at[0] <= self.west + 1 and self.south <= at[1] <= self.south + 1

    def land(self, cell):
        r, c = cell
        return 0 <= r < self.side and 0 <= c < self.side and self.heights[r * self.side + c] > 0

    def point(self, cell):
        n = self.side - 1
        return [self.west + cell[1] / n, self.south + 1 - cell[0] / n]

    def island(self, at):
        """The outline of the island at the point: the land cells (above 0, the sea's height) joined to the point's cell side
        by side or corner to corner, traced clockwise through the centres of its edge cells (Moore-neighbour tracing, from its
        first cell in reading order, until it enters that cell again as it first left it)."""
        n = self.side - 1
        start = (round((self.south + 1 - at[1]) * n), round((at[0] - self.west) * n))
        if not self.land(start):
            raise SystemExit(f"{self.name}: no land at {list(at)}")
        reach = round(REACH * n)
        cells, todo = {start}, [start]
        while todo:
            r, c = todo.pop()
            for q in ((r + dr, c + dc) for dr, dc in self.AROUND):
                if q not in cells and self.land(q):
                    if abs(q[0] - start[0]) > reach or abs(q[1] - start[1]) > reach:
                        raise SystemExit(f"{self.name}: the land at {list(at)} reaches farther than {REACH}° from it: no island")
                    cells.add(q)
                    todo.append(q)
        first = min(cells)  # its top row's westmost cell: sea to its west and north
        cell, back = first, 0  # back: the sea cell looked at last, as a direction from the cell (0: west)
        ring = [self.point(first)]
        for _ in range(8 * len(cells)):
            for turn in range(1, 9):
                d = (back + turn) % 8
                q = (cell[0] + self.AROUND[d][0], cell[1] + self.AROUND[d][1])
                if q in cells:
                    sea = (cell[0] + self.AROUND[d - 1][0], cell[1] + self.AROUND[d - 1][1])
                    cell, back = q, self.AROUND.index((sea[0] - q[0], sea[1] - q[1]))
                    break
            else:
                return ring  # a single cell
            ring.append(self.point(cell))
            if cell == first and back == 0:
                return ring
        raise SystemExit(f"{self.name}: the outline of the island at {list(at)} does not close")


def add_islands(features, islands, tiles):
    """Adds to its province each island of the cases that the province does not draw yet, traced from the SRTM tile that
    covers its point; returns their names."""
    by_code = {f["properties"]["code"]: f for f in features}
    traced = []
    for island in islands:
        at = tuple(island["at"])
        province = by_code.get(island["code"])
        if province is None:
            raise SystemExit(f"{island['en']}: no province {island['code']}")
        if any(holds(p, at) for p in polygons_of(province["geometry"])):
            continue  # Natural Earth draws it
        tile = next((t for t in tiles if t.covers(at)), None)
        if tile is None:
            raise SystemExit(f"{island['en']}: Natural Earth leaves it out, and no SRTM tile given covers {list(at)}")
        ring = ring_of(tile.island(at))
        if ring is None:
            raise SystemExit(f"{island['en']}: too small to draw")
        if not clockwise(ring):
            ring.reverse()  # as Natural Earth's outer rings run
        province["geometry"] = {"type": "MultiPolygon", "coordinates": polygons_of(province["geometry"]) + [[ring]]}
        traced.append(island["en"])
    for island in islands:
        at = tuple(island["at"])
        holders = [f["properties"]["code"] for f in features if any(holds(p, at) for p in polygons_of(f["geometry"]))]
        if holders != [island["code"]]:
            raise SystemExit(f"{island['en']} at {list(at)}: drawn in {holders or 'no province'}, not in {island['code']}")
    return traced


def main(src, tiles, cases, dst):
    doc = json.load(open(cases, encoding="utf-8"))
    table = doc["provinces"]
    by_en = {p["en"]: p for p in table}
    data = json.load(open(src, encoding="utf-8"))
    features = []
    for f in data["features"]:
        props = f.get("properties") or {}
        if props.get("adm0_a3") != "IRN":
            continue
        p = by_en.get(props.get("name_en"))
        if p is None:
            raise SystemExit(f"no province named {props.get('name_en')!r} in {cases}")
        # Natural Earth's own Persian name agrees with the table's
        if normalize(props.get("name_fa") or "") != normalize(p["name"]):
            raise SystemExit(f"{p['code']}: Natural Earth names it {props.get('name_fa')!r}, the table {p['name']!r}")
        g = f["geometry"]
        parts = [g["coordinates"]] if g["type"] == "Polygon" else g["coordinates"]
        polys = [q for q in (polygon(rings) for rings in parts) if q]
        geometry = {"type": "Polygon", "coordinates": polys[0]} if len(polys) == 1 else {"type": "MultiPolygon", "coordinates": polys}
        features.append({"type": "Feature", "properties": {"name": p["name"], "code": p["code"]}, "geometry": geometry})
    codes = sorted(f["properties"]["code"] for f in features)
    if codes != sorted(p["code"] for p in table):
        raise SystemExit(f"provinces found: {codes}")
    traced = add_islands(features, doc.get("islands", []), [Tile(t) for t in tiles])
    features.sort(key=lambda f: f["properties"]["code"])
    about = "Iran's 31 provinces, simplified from Natural Earth 1:10m Admin 1 (public domain, naturalearthdata.com)"
    if traced:
        about += f", with the islands it leaves out ({', '.join(traced)}) traced from NASA's SRTM 1 arc-second elevations (SRTMGL1 v003, public domain)"
    out = {
        "type": "FeatureCollection",
        "about": about + "; names and ISO 3166-2:IR codes from province-cases.json. Made with web/scripts/iran-map.py.",
        "features": features,
    }
    with open(dst, "w", encoding="utf-8", newline="\n") as fh:
        json.dump(out, fh, ensure_ascii=False, separators=(",", ":"))
        fh.write("\n")
    points = sum(len(r) for f in features for rings in polygons_of(f["geometry"]) for r in rings)
    print(f"{len(features)} provinces, {points} points; islands traced: {', '.join(traced) or 'none'}")


if __name__ == "__main__":
    if len(sys.argv) < 4:
        raise SystemExit(__doc__)
    main(sys.argv[1], sys.argv[2:-2], sys.argv[-2], sys.argv[-1])
