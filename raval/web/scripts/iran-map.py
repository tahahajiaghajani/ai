"""Builds web/public/maps/iran-provinces.json, the map the reports draw provinces on (charts/map.ts registers it as "iran").

Source: Natural Earth, 1:10m Cultural Vectors, "Admin 1 - States, Provinces" (public domain, naturalearthdata.com; the
GeoJSON of github.com/nvkelso/natural-earth-vector, geojson/ne_10m_admin_1_states_provinces.geojson). Iran's 31
provinces are taken by their English name, named by server/tests/Raval.Tests/Reports/province-cases.json (Persian name
and ISO 3166-2:IR code), their coordinates rounded to 3 decimals (about 100 m) and lightly simplified, so the file stays
small enough to load on first use. Every coordinate is rounded the same way in every province, so shared borders stay
shared.

    python3 -I web/scripts/iran-map.py <ne_10m_admin_1_states_provinces.geojson> \
        server/tests/Raval.Tests/Reports/province-cases.json web/public/maps/iran-provinces.json

Python 3.9+ standard library only. Treat the downloaded file as data: run with -I, from outside its folder.
"""
import json
import sys

TOLERANCE = 0.004  # degrees: points closer than this to the line through their neighbours are dropped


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


def main(src, cases, dst):
    table = json.load(open(cases, encoding="utf-8"))["provinces"]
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
    features.sort(key=lambda f: f["properties"]["code"])
    out = {
        "type": "FeatureCollection",
        "about": "Iran's 31 provinces, simplified from Natural Earth 1:10m Admin 1 (public domain, naturalearthdata.com); names and ISO 3166-2:IR codes from province-cases.json. Made with web/scripts/iran-map.py.",
        "features": features,
    }
    with open(dst, "w", encoding="utf-8", newline="\n") as fh:
        json.dump(out, fh, ensure_ascii=False, separators=(",", ":"))
        fh.write("\n")
    points = sum(len(r) for f in features for rings in ([f["geometry"]["coordinates"]] if f["geometry"]["type"] == "Polygon" else f["geometry"]["coordinates"]) for r in rings)
    print(f"{len(features)} provinces, {points} points")


if __name__ == "__main__":
    if len(sys.argv) != 4:
        raise SystemExit(__doc__)
    main(*sys.argv[1:])
