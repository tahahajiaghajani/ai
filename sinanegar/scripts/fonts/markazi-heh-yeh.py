#!/usr/bin/env python3
"""Give the book face the letter «ۀ» (U+06C0), which the Arabic web build of Markazi Text lacks.

Without it a browser borrows that one letter from another font on the device: it is drawn in a foreign hand,
stands above the line and no longer joins the letter before it («کتابخانۀ»). The face already writes «هٔ»
(U+0647 U+0654) well at every weight, because its mark positioning (GPOS 'mark') sets the hamza on each form
of «ه». So the letter is added in those terms:

  * cmap  U+06C0 -> uni06C0, a composite of uni0647 and uni0654 (the shape shown where no OpenType layout runs);
  * GSUB  a 'ccmp' lookup uni06C0 -> uni0647 uni0654, placed right after the font's own 'ccmp' lookup and before
          the positional forms, so «ه» then takes its final or isolated form and GPOS sets the hamza on it.
          Persian text is shaped with the default language system of 'arab', which is the one with 'ccmp';
  * hmtx, HVAR and GDEF follow uni0647, and the version string notes the change.

Input: files/markazi-text-arabic-wght-normal.woff2 of @fontsource-variable/markazi-text 5.3.1, unmodified:
    npm pack @fontsource-variable/markazi-text@5.3.1 && tar -xzf fontsource-variable-markazi-text-5.3.1.tgz
    python3 scripts/fonts/markazi-heh-yeh.py package/files/markazi-text-arabic-wght-normal.woff2 \\
        public/fonts/markazi-arabic.v2.woff2
Needs fontTools and brotli (pip install fonttools brotli). Every run writes the same bytes.
"""

import sys

from fontTools.otlLib.builder import buildLookup, buildMultipleSubstSubtable
from fontTools.ttLib import TTFont
from fontTools.ttLib.tables._g_l_y_f import ROUND_XY_TO_GRID, USE_MY_METRICS, Glyph, GlyphComponent

CODE, NEW, HEH, HAMZA = 0x06C0, "uni06C0", "uni0647", "uni0654"
# the tables a new glyph touches; every other table (GPOS, OS/2, fvar, STAT…) is written back byte for byte
CHANGED = ("head", "hhea", "maxp", "hmtx", "glyf", "loca", "gvar", "HVAR", "GDEF", "GSUB", "cmap", "post", "name")


def hamza_offset(font):
    """Where the font's own mark-to-base positioning puts the hamza on «ه», at the default weight."""
    for lookup in font["GPOS"].table.LookupList.Lookup:
        kind, subtables = lookup.LookupType, lookup.SubTable
        if kind == 9:
            kind, subtables = subtables[0].ExtensionLookupType, [s.ExtSubTable for s in subtables]
        if kind != 4:
            continue
        for sub in subtables:
            marks, bases = sub.MarkCoverage.glyphs, sub.BaseCoverage.glyphs
            if HAMZA in marks and HEH in bases:
                mark = sub.MarkArray.MarkRecord[marks.index(HAMZA)]
                base = sub.BaseArray.BaseRecord[bases.index(HEH)].BaseAnchor[mark.Class]
                return base.XCoordinate - mark.MarkAnchor.XCoordinate, base.YCoordinate - mark.MarkAnchor.YCoordinate
    sys.exit("the font sets no hamza on «ه»: nothing to build «ۀ» from")


def component(name, x, y, flags):
    c = GlyphComponent()
    c.glyphName, c.x, c.y, c.flags = name, x, y, flags
    return c


def main(src, dst):
    # the font's own bounds and maxima stay: they already cover the new glyph, which is drawn from two of its glyphs
    font = TTFont(src, recalcBBoxes=False, recalcTimestamp=False)
    for tag in CHANGED:  # read them while the glyph order is still the font's own
        font[tag]
    order = font.getGlyphOrder()
    if CODE in font.getBestCmap() or NEW in order:
        sys.exit(f"{src} already has U+06C0")

    # the glyph: «ه» with the hamza where the font's positioning would put it
    dx, dy = hamza_offset(TTFont(src))
    glyph = Glyph()
    glyph.numberOfContours = -1
    glyph.components = [component(HEH, 0, 0, USE_MY_METRICS | ROUND_XY_TO_GRID), component(HAMZA, dx, dy, ROUND_XY_TO_GRID)]
    font.setGlyphOrder(order + [NEW])
    glyf = font["glyf"]
    glyf[NEW] = glyph
    glyph.recalcBounds(glyf)
    advance = font["hmtx"][HEH][0]
    head, hhea, maxp = font["head"], font["hhea"], font["maxp"]
    points, contours, depth = glyph.getCompositeMaxpValues(glyf)
    if (
        glyph.xMin < head.xMin or glyph.yMin < head.yMin or glyph.xMax > head.xMax or glyph.yMax > head.yMax
        or glyph.xMin < hhea.minLeftSideBearing or advance - glyph.xMax < hhea.minRightSideBearing or glyph.xMax > hhea.xMaxExtent
        or points > maxp.maxCompositePoints or contours > maxp.maxCompositeContours or depth > maxp.maxComponentDepth
        or len(glyph.components) > maxp.maxComponentElements
    ):
        sys.exit("the new glyph goes past the font's recorded bounds or maxima")
    maxp.numGlyphs = len(font.getGlyphOrder())
    font["hmtx"][NEW] = (advance, glyph.xMin)
    hvar = font["HVAR"].table
    hvar.AdvWidthMap.mapping[NEW] = hvar.AdvWidthMap.mapping[HEH]
    if hvar.LsbMap is not None or hvar.RsbMap is not None:
        sys.exit("HVAR has side-bearing maps: map the new glyph in them too")
    classes = font["GDEF"].table.GlyphClassDef.classDefs
    classes[NEW] = classes[HEH]
    for table in font["cmap"].tables:
        if table.isUnicode():
            table.cmap[CODE] = NEW

    # ccmp: uni06C0 -> uni0647 uni0654, right after the font's own ccmp lookup
    gsub = font["GSUB"].table
    lookups = gsub.LookupList.Lookup
    if any(l.LookupType in (5, 6, 7) for l in lookups) or getattr(gsub, "FeatureVariations", None):
        sys.exit("some lookup or variation refers to others by index: renumber those too")
    ccmp = [r.Feature for r in gsub.FeatureList.FeatureRecord if r.FeatureTag == "ccmp"]
    if not ccmp:
        sys.exit("the font has no ccmp feature to carry the decomposition")
    at = max(i for f in ccmp for i in f.LookupListIndex) + 1
    lookups.insert(at, buildLookup([buildMultipleSubstSubtable({NEW: [HEH, HAMZA]})]))
    gsub.LookupList.LookupCount = len(lookups)
    for record in gsub.FeatureList.FeatureRecord:
        feature = record.Feature
        feature.LookupListIndex = sorted([i + 1 if i >= at else i for i in feature.LookupListIndex] + ([at] if record.FeatureTag == "ccmp" else []))
        feature.LookupCount = len(feature.LookupListIndex)

    for record in font["name"].names:
        if record.nameID == 5:
            record.string = record.toUnicode() + "; adds U+06C0 (Sinanegar)"

    font.flavor = "woff2"
    font.save(dst)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2])
