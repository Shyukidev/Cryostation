"""Drawing primitives shared by the placeholder-art scenes.

Scenes describe artwork as filled or stroked path geometry with solid, linear or radial
brushes. The same description is emitted as an Avalonia DrawingImage (the shipped asset)
and as SVG (an optional preview for reviewing compositions). Standard library only.
"""
import math

W, H = 1600, 1000


def num(value):
    text = f"{value:.1f}"
    if text.endswith(".0"):
        text = text[:-2]
    return "0" if text == "-0" else text


def pct(value):
    text = f"{value * 100:.2f}".rstrip("0").rstrip(".")
    return f"{text}%"


# Colors are (r, g, b, a) with channels 0..255 and alpha 0..1.
def rgb(hex_text, alpha=1.0):
    h = hex_text.lstrip("#")
    return (int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16), alpha)


def with_alpha(color, alpha):
    return (color[0], color[1], color[2], alpha)


def mix(a, b, t):
    t = max(0.0, min(1.0, t))
    return tuple(a[i] + (b[i] - a[i]) * t for i in range(4))


def _channels(color):
    r, g, b, a = color
    clamp = lambda v: max(0, min(255, round(v)))
    return clamp(r), clamp(g), clamp(b), clamp(a * 255)


def xaml_color(color):
    r, g, b, a = _channels(color)
    return f"#{a:02X}{r:02X}{g:02X}{b:02X}"


def svg_color(color):
    r, g, b, a = _channels(color)
    return f"#{r:02X}{g:02X}{b:02X}{a:02X}"


class Solid:
    def __init__(self, color):
        self.color = color


class Linear:
    """Gradient between two points given as fractions of the geometry's bounding box."""

    def __init__(self, start, end, stops):
        self.start, self.end, self.stops = start, end, stops


class Radial:
    """Radial gradient; center, origin and radii are fractions of the geometry's bounding box."""

    def __init__(self, stops, center=(0.5, 0.5), radius=(0.5, 0.5), origin=None):
        self.stops, self.center, self.radius = stops, center, radius
        self.origin = origin or center


def glow(color, peak, mid=None):
    """Soft falloff stops for a radial glow sprite."""
    stops = [(0.0, with_alpha(color, peak))]
    if mid is not None:
        stops.append((0.45, with_alpha(color, mid)))
    stops.append((1.0, with_alpha(color, 0.0)))
    return Radial(stops)


def poly(points, close=True):
    head, *rest = points
    data = f"M{num(head[0])},{num(head[1])}"
    if rest:
        data += " L" + " ".join(f"{num(x)},{num(y)}" for x, y in rest)
    return data + (" Z" if close else "")


def rect(x, y, w, h):
    return poly([(x, y), (x + w, y), (x + w, y + h), (x, y + h)])


def ellipse(cx, cy, rx, ry):
    return (f"M{num(cx - rx)},{num(cy)} A{num(rx)},{num(ry)} 0 1 0 {num(cx + rx)},{num(cy)} "
            f"A{num(rx)},{num(ry)} 0 1 0 {num(cx - rx)},{num(cy)} Z")


def circle_points(cx, cy, rx, ry, count=24, rotation=0.0):
    return [(cx + rx * math.cos(rotation + 2 * math.pi * k / count),
             cy + ry * math.sin(rotation + 2 * math.pi * k / count)) for k in range(count)]


def cells_path(cells, size):
    """Merges grid cells into horizontal runs; returns path data or None."""
    rows = {}
    for cx, cy in cells:
        rows.setdefault(cy, set()).add(cx)
    parts = []
    for cy in sorted(rows):
        xs = sorted(rows[cy])
        start = prev = xs[0]
        for x in xs[1:] + [None]:
            if x is not None and x == prev + 1:
                prev = x
                continue
            parts.append(rect(start * size, cy * size, (prev - start + 1) * size, size))
            if x is not None:
                start = prev = x
    return " ".join(parts) if parts else None


class Art:
    def __init__(self, key, description):
        self.key, self.description, self.ops = key, description, []

    def fill(self, data, brush, even_odd=False):
        if data:
            self.ops.append(("fill", data, _brush(brush), even_odd))

    def stroke(self, data, brush, thickness):
        if data:
            self.ops.append(("stroke", data, _brush(brush), thickness))

    def cells(self, cells, size, color):
        self.fill(cells_path(cells, size), color)


def _brush(brush):
    return Solid(brush) if isinstance(brush, tuple) else brush


def vignette(art, center=(0.5, 0.5), strength=0.85, radius=(0.75, 0.8)):
    art.fill(rect(0, 0, W, H), Radial([
        (0.0, rgb("#000000", 0.0)), (0.55, rgb("#000000", strength * 0.22)),
        (0.82, rgb("#000000", strength * 0.62)), (1.0, rgb("#000000", strength))],
        center=center, radius=radius))
