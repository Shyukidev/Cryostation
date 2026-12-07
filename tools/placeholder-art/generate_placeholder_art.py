"""Generates the launcher's original placeholder artwork.

Writes src/Launcher.App/Artwork/PlaceholderArtwork.axaml, a resource dictionary of vector
DrawingImage compositions (1600 x 1000). Deterministic and standard-library only:

    python tools/placeholder-art/generate_placeholder_art.py [--svg-dir DIR]

--svg-dir additionally writes SVG previews for reviewing compositions outside the app.
The compositions are original atmosphere studies; they contain no game characters, logos or
official art. See docs/ARTWORK.md.
"""
import argparse
import importlib
import pathlib

from emit import to_svg, to_xaml

SCENES = ["scene_candlelight", "scene_pixel_night", "scene_abyss", "scene_neutral"]
ROOT = pathlib.Path(__file__).resolve().parents[2]
OUTPUT = ROOT / "src" / "Launcher.App" / "Artwork" / "PlaceholderArtwork.axaml"

HEADER = """<!--
  Original placeholder artwork. GENERATED FILE: edit tools/placeholder-art and run
  generate_placeholder_art.py instead of editing this file by hand.
  These compositions are original atmosphere studies with no game characters, logos or official
  art. Licensed artwork replaces them per slot; see docs/ARTWORK.md.
-->
<ResourceDictionary xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--svg-dir", type=pathlib.Path, help="also write SVG previews here")
    parser.add_argument("--only", help="build a single scene module (preview only)")
    args = parser.parse_args()

    names = [args.only] if args.only else SCENES
    arts = [importlib.import_module(name).build() for name in names]
    if args.svg_dir:
        args.svg_dir.mkdir(parents=True, exist_ok=True)
        for art in arts:
            (args.svg_dir / f"{art.key}.svg").write_text(to_svg(art), encoding="utf-8")
    if not args.only:
        body = "\n".join(to_xaml(art) for art in arts)
        OUTPUT.write_text(HEADER + body + "</ResourceDictionary>\n", encoding="utf-8", newline="\r\n")
        print(f"Wrote {OUTPUT.relative_to(ROOT)} ({OUTPUT.stat().st_size // 1024} KB, "
              f"{sum(len(art.ops) for art in arts)} drawings)")


if __name__ == "__main__":
    main()
