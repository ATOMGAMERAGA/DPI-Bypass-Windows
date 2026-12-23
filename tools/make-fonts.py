#!/usr/bin/env python3
"""Regenerates src/DpiBypass.App/Assets/Fonts from the published Inter font files.

The app carries two weights of Inter (https://github.com/rsms/inter, SIL Open Font
License 1.1). Three things are done to them, and nothing is redrawn:

  subset   Latin, Greek and Cyrillic letters, currency and the signs a sentence needs;
           Windows' own font is behind it for everything else
  hinted   ttfautohint, because WPF draws small text on an ordinary monitor visibly
           sharper with instructions than without, and Inter is published without any
  spaced   lines as far apart as in Segoe UI, which every page was laid out with; Inter's
           own are tight for sentences that wrap

Usage:  pip install fonttools ttfautohint-py && python3 tools/make-fonts.py
"""

from __future__ import annotations

import hashlib
import io
import pathlib
import tarfile
import urllib.request

from fontTools import subset
from fontTools.ttLib import TTFont
from ttfautohint import ttfautohint

SOURCE = "https://registry.npmjs.org/@expo-google-fonts/inter/-/inter-0.4.3.tgz"
SHA512 = (
    "c179ac534c68fe613807a31b9585cb6b44005db4a79075eaa9a5f7d6c5d56c8d"
    "991fd03e74c5fbcee911f9ad14794dece3a19d52df5e859b6ca8ab09a03a29b7"
)
WEIGHTS = {
    "package/400Regular/Inter_400Regular.ttf": "Inter-Regular.ttf",
    "package/600SemiBold/Inter_600SemiBold.ttf": "Inter-SemiBold.ttf",
}
LETTERS = (
    "U+0020-007E,U+00A0-017F,U+0192,U+0218-021B,U+02C6-02DD,U+0300-0304,U+0306-030C,"
    "U+0326-0328,U+0370-03FF,U+0400-045F,U+0490-0491,U+1E9E,U+2010-2015,U+2018-201E,"
    "U+2020-2022,U+2026,U+2030,U+2032-2033,U+2039-203A,U+2044,U+2070-2089,U+20A0-20BF,"
    "U+2116,U+2122,U+2190-2193,U+2196-2199,U+2212,U+221E,U+2248,U+2260,U+2264-2265,"
    "U+2713,U+2717"
)
FEATURES = ["kern", "mark", "mkmk", "ccmp", "locl", "calt", "liga", "tnum", "case", "frac", "sups", "subs"]
LINE = 1.33
TARGET = pathlib.Path(__file__).resolve().parent.parent / "src/DpiBypass.App/Assets/Fonts"


def space(font: TTFont) -> None:
    """Puts the added room half above and half below, so capitals stay in the middle."""
    header, metrics, size = font["hhea"], font["OS/2"], font["head"].unitsPerEm
    room = round(size * LINE) - (header.ascent - header.descent)
    top, bottom = header.ascent + room // 2, -header.descent + (room - room // 2)
    header.ascent, header.descent, header.lineGap = top, -bottom, 0
    metrics.sTypoAscender, metrics.sTypoDescender, metrics.sTypoLineGap = top, -bottom, 0
    metrics.usWinAscent, metrics.usWinDescent = top, bottom


def main() -> None:
    with urllib.request.urlopen(SOURCE) as response:
        package = response.read()
    if hashlib.sha512(package).hexdigest() != SHA512:
        raise SystemExit("The download is not the package this was made from.")

    with tarfile.open(fileobj=io.BytesIO(package)) as files:
        for source, name in WEIGHTS.items():
            font = TTFont(files.extractfile(source), recalcTimestamp=False)
            made = font["head"].modified - 2082844800  # so that every run gives the same file
            options = subset.Options(
                layout_features=FEATURES, name_IDs=["*"], name_languages=["*"], notdef_outline=True, glyph_names=False
            )
            subsetter = subset.Subsetter(options)
            subsetter.populate(unicodes=subset.parse_unicodes(LETTERS))
            subsetter.subset(font)
            space(font)
            plain = io.BytesIO()
            font.save(plain)
            (TARGET / name).write_bytes(
                ttfautohint(
                    in_buffer=plain.getvalue(),
                    hinting_range_min=8,
                    hinting_range_max=60,
                    hinting_limit=120,
                    increase_x_height=0,  # it makes 13 px text look taller than 12 px by two
                    no_info=True,
                    epoch=made,
                )
            )
        (TARGET / "OFL.txt").write_bytes(files.extractfile("package/LICENSE_FONT").read())


if __name__ == "__main__":
    main()
