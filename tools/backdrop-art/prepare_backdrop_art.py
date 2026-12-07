"""Prepares the painted shell backdrop and crystal overlays for Launcher.App.

The source paintings are generated images kept outside the repository (see
docs/ARTWORK.md#shell-backdrop). This script turns them into the bundled assets:

* The backdrop is copied byte for byte, so its hash matches the source.
* Each crystal overlay is painted on pure black. The script crops it to the painted
  area, optionally reduces it by an integer factor, and converts black to transparency
  so the crystals can sit over the backdrop.

Only the Python standard library is used:

    python tools/backdrop-art/prepare_backdrop_art.py \
        --backdrop <backdrop.png> --edge <edge-crystals.png> --corner <corner-crystals.png>
"""

from __future__ import annotations

import argparse
import hashlib
import shutil
import struct
import sys
import zlib
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
OUTPUT_DIR = REPO_ROOT / "src" / "Launcher.App" / "Assets" / "Backdrop"
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"

# Pixels whose brightest channel is below NOISE_FLOOR become fully transparent, and
# pixels at or above OPAQUE_LEVEL become fully opaque. Between them alpha rises linearly.
NOISE_FLOOR = 0.035
OPAQUE_LEVEL = 0.55
CROP_MARGIN = 8


class Image:
    def __init__(self, width: int, height: int, channels: int, rows: list[bytearray]):
        self.width = width
        self.height = height
        self.channels = channels
        self.rows = rows


def read_png(path: Path) -> Image:
    data = path.read_bytes()
    if data[:8] != PNG_SIGNATURE:
        raise ValueError(f"{path.name} is not a PNG file")
    pos = 8
    compressed = bytearray()
    header = None
    while pos < len(data):
        (length,) = struct.unpack(">I", data[pos:pos + 4])
        tag = data[pos + 4:pos + 8]
        body = data[pos + 8:pos + 8 + length]
        pos += 12 + length
        if tag == b"IHDR":
            header = struct.unpack(">IIBBBBB", body)
        elif tag == b"IDAT":
            compressed.extend(body)
        elif tag == b"IEND":
            break
    if header is None:
        raise ValueError(f"{path.name} has no IHDR chunk")
    width, height, bit_depth, colour_type, _, _, interlace = header
    if bit_depth != 8 or colour_type not in (2, 6) or interlace != 0:
        raise ValueError(f"{path.name} must be a non-interlaced 8-bit RGB or RGBA PNG")
    channels = 3 if colour_type == 2 else 4
    raw = zlib.decompress(bytes(compressed))
    stride = width * channels
    rows: list[bytearray] = []
    previous = bytearray(stride)
    offset = 0
    for _ in range(height):
        kind = raw[offset]
        line = bytearray(raw[offset + 1:offset + 1 + stride])
        offset += 1 + stride
        unfilter(kind, line, previous, channels)
        rows.append(line)
        previous = line
    return Image(width, height, channels, rows)


def unfilter(kind: int, line: bytearray, previous: bytearray, bpp: int) -> None:
    if kind == 0:
        return
    if kind == 1:
        for i in range(bpp, len(line)):
            line[i] = (line[i] + line[i - bpp]) & 0xFF
    elif kind == 2:
        for i in range(len(line)):
            line[i] = (line[i] + previous[i]) & 0xFF
    elif kind == 3:
        for i in range(len(line)):
            left = line[i - bpp] if i >= bpp else 0
            line[i] = (line[i] + ((left + previous[i]) >> 1)) & 0xFF
    elif kind == 4:
        for i in range(len(line)):
            a = line[i - bpp] if i >= bpp else 0
            b = previous[i]
            c = previous[i - bpp] if i >= bpp else 0
            p = a + b - c
            pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
            predictor = a if pa <= pb and pa <= pc else (b if pb <= pc else c)
            line[i] = (line[i] + predictor) & 0xFF
    else:
        raise ValueError(f"unknown PNG filter type {kind}")


def write_png(path: Path, width: int, height: int, rows: list[bytearray]) -> None:
    stride = width * 4
    raw = bytearray()
    for line in rows:
        # The Sub filter compresses the soft crystal gradients well and keeps encoding simple.
        filtered = bytearray(stride)
        filtered[:4] = line[:4]
        for i in range(4, stride):
            filtered[i] = (line[i] - line[i - 4]) & 0xFF
        raw.append(1)
        raw.extend(filtered)

    def chunk(tag: bytes, body: bytes) -> bytes:
        crc = zlib.crc32(tag + body) & 0xFFFFFFFF
        return struct.pack(">I", len(body)) + tag + body + struct.pack(">I", crc)

    header = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    path.write_bytes(
        PNG_SIGNATURE
        + chunk(b"IHDR", header)
        + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
        + chunk(b"IEND", b""))


def painted_bounds(image: Image) -> tuple[int, int, int, int]:
    threshold = int(NOISE_FLOOR * 255)
    left, top, right, bottom = image.width, image.height, -1, -1
    for y, line in enumerate(image.rows):
        for x in range(image.width):
            base = x * image.channels
            if max(line[base], line[base + 1], line[base + 2]) > threshold:
                left = min(left, x)
                right = max(right, x)
                top = min(top, y)
                bottom = y
    if right < 0:
        raise ValueError("the overlay contains no painted pixels")
    return (
        max(0, left - CROP_MARGIN),
        max(0, top - CROP_MARGIN),
        min(image.width, right + 1 + CROP_MARGIN),
        min(image.height, bottom + 1 + CROP_MARGIN))


def crop_and_reduce(image: Image, bounds: tuple[int, int, int, int], factor: int) -> Image:
    # Painted over black, each pixel is effectively premultiplied, so a plain box average
    # reduces it without dark or light fringes.
    left, top, right, bottom = bounds
    width = (right - left) // factor
    height = (bottom - top) // factor
    channels = image.channels
    area = factor * factor
    rows: list[bytearray] = []
    for y in range(height):
        line = bytearray(width * 3)
        for x in range(width):
            totals = [0, 0, 0]
            for dy in range(factor):
                source = image.rows[top + y * factor + dy]
                for dx in range(factor):
                    base = (left + x * factor + dx) * channels
                    totals[0] += source[base]
                    totals[1] += source[base + 1]
                    totals[2] += source[base + 2]
            line[x * 3:x * 3 + 3] = bytes((t + area // 2) // area for t in totals)
        rows.append(line)
    return Image(width, height, 3, rows)


def black_to_alpha(image: Image) -> list[bytearray]:
    # Alpha follows the brightest channel, and dividing by alpha recovers the colour, so the
    # result composited over black reproduces the source.
    floor = NOISE_FLOOR * 255
    span = (OPAQUE_LEVEL - NOISE_FLOOR) * 255
    rows: list[bytearray] = []
    for line in image.rows:
        out = bytearray(image.width * 4)
        for x in range(image.width):
            r, g, b = line[x * 3], line[x * 3 + 1], line[x * 3 + 2]
            alpha = (max(r, g, b) - floor) / span
            if alpha <= 0:
                continue
            alpha = min(alpha, 1.0)
            out[x * 4] = min(255, round(r / alpha))
            out[x * 4 + 1] = min(255, round(g / alpha))
            out[x * 4 + 2] = min(255, round(b / alpha))
            out[x * 4 + 3] = round(alpha * 255)
        rows.append(out)
    return rows


def prepare_overlay(source: Path, destination: Path, factor: int) -> None:
    image = read_png(source)
    bounds = painted_bounds(image)
    reduced = crop_and_reduce(image, bounds, factor)
    write_png(destination, reduced.width, reduced.height, black_to_alpha(reduced))
    print(f"{destination.name}: crop {bounds} of {image.width}x{image.height}, "
          f"reduced {factor}x to {reduced.width}x{reduced.height}, "
          f"{destination.stat().st_size:,} bytes")


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--backdrop", type=Path, required=True, help="painted backdrop PNG, copied as is")
    parser.add_argument("--edge", type=Path, required=True, help="right-edge crystal PNG on black")
    parser.add_argument("--corner", type=Path, required=True, help="corner crystal PNG on black")
    parser.add_argument("--edge-factor", type=int, default=1, choices=(1, 2, 3, 4))
    parser.add_argument("--corner-factor", type=int, default=2, choices=(1, 2, 3, 4))
    args = parser.parse_args(argv)

    read_png(args.backdrop)
    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    backdrop = OUTPUT_DIR / "Backdrop.png"
    shutil.copyfile(args.backdrop, backdrop)
    digest = hashlib.sha256(backdrop.read_bytes()).hexdigest()
    print(f"{backdrop.name}: copied, sha256 {digest}")
    prepare_overlay(args.edge, OUTPUT_DIR / "CrystalsEdge.png", args.edge_factor)
    prepare_overlay(args.corner, OUTPUT_DIR / "CrystalsCorner.png", args.corner_factor)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
