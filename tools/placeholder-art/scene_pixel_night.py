"""Pixel night: a moonlit castle silhouette drawn on an 8 px grid.

Original atmosphere study used as the Skul: The Hero Slayer placeholder. It deliberately
contains no characters, logos or official art from the game.
"""
import math
import random

from artlib import Art, H, Linear, W, ellipse, glow, rect, rgb, vignette

P = 8
COLS, ROWS = W // P, H // P + 1
MOON = (131, 36, 13.5)


def sky(art):
    bands = ["#0B0A1E", "#100C28", "#171132", "#20143D", "#2B1847", "#3A1C51", "#4D2158", "#62275C", "#7A305F"]
    height = 10
    for index, color in enumerate(bands):
        top = index * height
        rows = ROWS - top if index == len(bands) - 1 else height
        art.fill(rect(0, top * P, W, rows * P), rgb(color))
    for index in range(1, len(bands)):
        boundary = index * height
        art.cells({(x, boundary) for x in range(COLS) if (x + boundary) % 2 == 0}, P, rgb(bands[index - 1]))
        art.cells({(x, boundary + 1) for x in range(COLS) if (x + boundary) % 4 == 0}, P, rgb(bands[index - 1]))


def stars(art, rng):
    mx, my, mr = MOON
    groups = {"#F2EEFF": set(), "#B7ABFF": set(), "#FFE2C4": set()}
    for y in range(0, 62):
        for x in range(COLS):
            if math.hypot(x - mx, y - my) < mr + 12 or rng.random() > 0.011 * (1.2 - y / 62):
                continue
            groups[rng.choice(list(groups))].add((x, y))
    for color, cells in groups.items():
        art.cells(cells, P, rgb(color, 0.8))
    for x, y in ((22, 9), (61, 21), (92, 6), (171, 14), (188, 33), (44, 40)):
        art.cells({(x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1)}, P, rgb("#CFC6FF", 0.45))
        art.cells({(x, y)}, P, rgb("#FFFFFF", 0.95))


def moon(art):
    mx, my, mr = MOON
    art.fill(ellipse(mx * P + 4, my * P + 4, 470, 470), glow(rgb("#B47BD2"), 0.26, 0.08))
    rings = [(mr + 3, lambda x, y: True, 0.14), (mr + 7, lambda x, y: (x + y) % 2 == 0, 0.12),
             (mr + 12, lambda x, y: (x + y) % 4 == 0, 0.10)]
    inner = mr
    for outer, pattern, alpha in rings:
        cells = {(x, y) for x in range(int(mx - outer) - 1, int(mx + outer) + 2)
                 for y in range(int(my - outer) - 1, int(my + outer) + 2)
                 if inner < math.hypot(x - mx, y - my) <= outer and pattern(x, y)}
        art.cells(cells, P, rgb("#EAD8F2", alpha))
        inner = outer
    disc = {(x, y) for x in range(int(mx - mr) - 1, int(mx + mr) + 2)
            for y in range(int(my - mr) - 1, int(my + mr) + 2) if math.hypot(x - mx, y - my) <= mr}
    art.cells(disc, P, rgb("#F4E7CD"))
    shade = {(x, y) for x, y in disc if math.hypot(x - (mx - 4), y - (my - 4)) > mr}
    deep = {(x, y) for x, y in disc if math.hypot(x - (mx - 6), y - (my - 6)) > mr * 1.08}
    art.cells(shade, P, rgb("#DCC7A7"))
    art.cells(deep, P, rgb("#C4AD8C"))
    craters = {(mx - 5, my - 4), (mx - 4, my - 4), (mx - 5, my - 3), (mx + 3, my - 7), (mx + 4, my - 7),
               (mx - 8, my + 2), (mx + 1, my + 1), (mx + 2, my + 1), (mx + 2, my + 2), (mx - 2, my + 6)}
    art.cells({(int(x), int(y)) for x, y in craters}, P, rgb("#CDB894"))


def cloud(art, puffs, color, light, shadow):
    cells = set()
    base = max(cy for _, cy, _ in puffs)
    for cx, cy, radius in puffs:
        cells.update((x, y) for x in range(int(cx - radius) - 1, int(cx + radius) + 2)
                     for y in range(int(cy - radius) - 1, base + 1)
                     if math.hypot((x - cx) * 0.8, y - cy) <= radius)
    tops, bottoms = {}, {}
    for x, y in cells:
        tops[x] = min(tops.get(x, y), y)
        bottoms[x] = max(bottoms.get(x, y), y)
    art.cells(cells, P, color)
    art.cells({(x, y) for x, y in bottoms.items()}, P, shadow)
    art.cells({(x, y) for x, y in tops.items()}, P, light)


def ridge(rng, base, amplitude, start=0, end=COLS, smooth=3):
    heights, level = [], base
    for _ in range(start, end):
        level += rng.choice((-1, 0, 0, 1))
        level = max(base - amplitude, min(base + amplitude, level))
        heights.append(level)
    return [round(sum(heights[max(0, i - smooth):i + smooth + 1]) / len(heights[max(0, i - smooth):i + smooth + 1]))
            for i in range(len(heights))]


def silhouette(art, heights, color, rim=None, start=0):
    cells = {(start + i, y) for i, top in enumerate(heights) for y in range(top, ROWS)}
    art.cells(cells, P, color)
    if rim:
        art.cells({(start + i, top) for i, top in enumerate(heights)}, P, rim)


def castle(art):
    body = set()

    def block(x0, x1, y0, y1):
        body.update((x, y) for x in range(x0, x1 + 1) for y in range(y0, y1 + 1))

    def roof(center, half, bottom, step):
        for row in range(half * step + 1):
            width = row // step
            body.update((x, bottom - half * step + row) for x in range(center - width, center + width + 1))

    def crenels(x0, x1, y):
        body.update((x, y) for x in range(x0, x1 + 1) if (x - x0) % 2 == 0)

    hill = {}
    for x in range(92, 182):
        hill[x] = 77 + round(((x - 136) / 42) ** 2 * 16)
    block(116, 156, 66, 80)
    crenels(116, 156, 65)
    block(126, 146, 50, 66)
    crenels(126, 146, 49)
    block(133, 139, 36, 50)
    roof(136, 3, 35, 3)
    body.update({(136, 24), (136, 25)})
    block(116, 122, 52, 66)
    roof(119, 3, 51, 2)
    block(150, 156, 47, 66)
    roof(153, 3, 46, 3)
    block(142, 144, 44, 50)
    roof(143, 1, 43, 2)
    for x, top in hill.items():
        body.update((x, y) for y in range(top, ROWS))
    tops = {}
    for x, y in body:
        tops[x] = min(tops.get(x, y), y)
    art.cells(body, P, rgb("#0E0719"))
    art.cells({(x, y) for x, y in tops.items() if 110 <= x <= 160}, P, rgb("#3A2658"))
    art.cells({(137, 24), (138, 24), (137, 25)}, P, rgb("#A3304B"))

    windows = [(128, 56), (128, 57), (144, 55), (144, 56), (136, 42), (136, 43), (119, 58), (119, 59),
               (153, 53), (153, 54), (153, 60), (153, 61), (131, 70), (141, 70)]
    for x, y in windows[::2]:
        art.fill(ellipse(x * P + 4, y * P + 8, 26, 26), glow(rgb("#FFA24A"), 0.28))
    art.cells(set(windows), P, rgb("#FFB653"))
    art.cells({(x, y) for x, y in windows if y % 2 == 0}, P, rgb("#FFD98A"))
    gate = {(x, y) for x in range(134, 139) for y in range(74, 80)} - {(134, 74), (138, 74)}
    art.fill(ellipse(136 * P + 4, 77 * P, 90, 60), glow(rgb("#E8783A"), 0.35))
    art.cells(gate, P, rgb("#E27A3B"))
    art.cells({(x, y) for x, y in gate if y <= 75}, P, rgb("#F7A65A"))


def foreground(art, rng):
    ground = ridge(rng, 106, 2, smooth=4)
    cells = {(x, y) for x, top in enumerate(ground) for y in range(top, ROWS)}
    for x in (28, 46, 170, 188):
        top = ground[x]
        cells.update((x, y) for y in range(top - 6, top))
        cells.update((x + dx, top - 5) for dx in (-1, 1))
    for x in (36, 58, 179):
        top = ground[x]
        cells.update((x + dx, y) for dx in range(3) for y in range(top - 4, top) if not (y == top - 4 and dx != 1))
    trunk = 12
    cells.update((x, y) for x in range(trunk, trunk + 3) for y in range(84, ground[trunk] + 1))
    for length, (dx, dy), start in ((9, (1, -1), 92), (7, (-1, -1), 88), (6, (1, -1), 86), (5, (-1, -1), 95)):
        x, y = trunk + 1, start
        for _ in range(length):
            x, y = x + dx, y + dy
            cells.update({(x, y), (x, y + 1)})
    art.cells(cells, P, rgb("#0A0613"))
    rim = {(x, y) for x, y in cells if (x, y - 1) not in cells and y < 106}
    art.cells(rim, P, rgb("#3A2752"))


def build():
    rng = random.Random(2018)
    art = Art("Artwork.Skul", "Pixel night: original placeholder composition for Skul: The Hero Slayer")
    sky(art)
    stars(art, rng)
    moon(art)
    cloud(art, [(108, 44, 2.5), (114, 42, 3.5), (121, 43, 3), (127, 45, 2)],
          rgb("#3A2659", 0.96), rgb("#9C7FB4"), rgb("#2A1B45"))
    cloud(art, [(24, 54, 3), (32, 51, 4.5), (41, 53, 3.5), (49, 55, 2.5)],
          rgb("#3B2357", 0.9), rgb("#6E5290"), rgb("#2C1A45"))
    cloud(art, [(170, 22, 2.5), (176, 20, 3.5), (183, 21, 3), (189, 23, 2)],
          rgb("#251843", 0.92), rgb("#5A4580"), rgb("#1B1233"))
    art.fill(ellipse(1050, 610, 980, 210), glow(rgb("#C2486F"), 0.22, 0.08))
    silhouette(art, ridge(rng, 72, 6), rgb("#2B1846"), rgb("#432763"))
    art.fill(rect(0, 74 * P, W, 10 * P), Linear((0.5, 0), (0.5, 1), [
        (0, rgb("#6B3F82", 0)), (0.5, rgb("#6B3F82", 0.32)), (1, rgb("#6B3F82", 0))]))
    silhouette(art, ridge(rng, 86, 4), rgb("#1A0F2E"), rgb("#2C1B45"))
    castle(art)
    art.fill(rect(0, 88 * P, W, 18 * P), Linear((0.5, 0), (0.5, 1), [
        (0, rgb("#4C2D66", 0)), (0.6, rgb("#4C2D66", 0.28)), (1, rgb("#4C2D66", 0))]))
    foreground(art, rng)
    for _ in range(12):
        x, y = rng.randint(92, 190), rng.randint(58, 98)
        art.fill(ellipse(x * P + 4, y * P + 4, 18, 18), glow(rgb("#FF9A45"), 0.3))
        art.cells({(x, y)}, P, rgb("#FFB25E", 0.9))
    vignette(art, center=(0.62, 0.42), strength=0.8, radius=(0.78, 0.9))
    return art
