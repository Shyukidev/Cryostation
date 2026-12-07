"""Candlelight: a dark plank cabin, a single candle and a spread of blank parchment cards.

Original atmosphere study used as the Inscryption placeholder. It deliberately contains no
characters, logos, card designs or sigils from the game.
"""
import math
import random

from artlib import (Art, H, Linear, Radial, W, ellipse, glow, mix, poly, rect, rgb, vignette,
                    with_alpha)

HORIZON, DEPTH_K, FOCAL, CENTER_X = 180, 820, 820, 800
TABLE_Y = 640
CANDLE_X, CANDLE_BASE_Y = 1110, 692
CANDLE_PLANE = ((CANDLE_X - CENTER_X) * (DEPTH_K / (CANDLE_BASE_Y - HORIZON)) / FOCAL,
                DEPTH_K / (CANDLE_BASE_Y - HORIZON))


def project(x, d):
    """Table-plane point (lateral x, depth d) to screen coordinates."""
    return CENTER_X + FOCAL * x / d, HORIZON + DEPTH_K / d


def card_point(card, u, v):
    cx, cd, angle = card
    c, s = math.cos(angle), math.sin(angle)
    return project(cx + u * c - v * s, cd + u * s + v * c)


def card_quad(card, half_w, half_h, inset=0.0):
    w, h = half_w - inset, half_h - inset
    return [card_point(card, u, v) for u, v in ((-w, -h), (w, -h), (w, h), (-w, h))]


def wall(art, rng):
    art.fill(rect(0, 0, W, H), rgb("#0C0806"))
    x = -20
    while x < W:
        width = rng.uniform(92, 128)
        tone = rgb("#170F0A") if rng.random() < 0.5 else rgb("#1C130C")
        art.fill(rect(x, -10, width, TABLE_Y + 20), tone)
        for _ in range(2):
            gx = x + rng.uniform(12, width - 12)
            sway = rng.uniform(-6, 6)
            art.stroke(f"M{gx:.1f},0 C{gx + sway:.1f},220 {gx - sway:.1f},420 {gx + sway / 2:.1f},{TABLE_Y}",
                       rgb("#2A1C12", 0.35), 1.2)
        if rng.random() < 0.35:
            ky = rng.uniform(80, 560)
            art.fill(ellipse(x + width / 2, ky, 7, 11), rgb("#0E0907", 0.8))
        art.fill(rect(x + width - 1.5, -10, 3, TABLE_Y + 20), rgb("#070403"))
        x += width

    # Shelf with jars and books on the left wall, mostly in shadow.
    art.fill(rect(70, 332, 470, 14), rgb("#1F150D"))
    art.fill(rect(70, 332, 470, 2), rgb("#3B2817", 0.8))
    art.fill(rect(70, 346, 470, 26), Linear((0.5, 0), (0.5, 1), [(0, rgb("#000000", 0.55)), (1, rgb("#000000", 0))]))
    items = [(96, 52, 74, "#1A120C"), (160, 40, 96, "#20160E"), (214, 30, 58, "#18110B"),
             (300, 22, 120, "#21160D"), (324, 22, 112, "#1A110A"), (348, 22, 104, "#241810"),
             (410, 58, 66, "#1C130C"), (482, 34, 88, "#1E140C")]
    for ix, width, height, tone in items:
        top = 332 - height
        art.fill(poly([(ix, 332), (ix, top + 8), (ix + 6, top), (ix + width - 6, top),
                       (ix + width, top + 8), (ix + width, 332)]), rgb(tone))
        art.fill(rect(ix + width - 2, top + 8, 2, height - 8), rgb("#6B4A2A", 0.16))
        art.fill(rect(ix + 6, top, width - 12, 2), rgb("#6B4A2A", 0.22))


def table(art):
    art.fill(rect(0, TABLE_Y - 40, W, 40), Linear((0.5, 0), (0.5, 1), [
        (0, rgb("#000000", 0)), (1, rgb("#000000", 0.55))]))
    art.fill(rect(-10, TABLE_Y, W + 20, H - TABLE_Y + 10), Linear((0.5, 0), (0.5, 1), [
        (0, rgb("#2C1B0F")), (0.45, rgb("#21140B")), (1, rgb("#120B06"))]))
    far_d = DEPTH_K / (TABLE_Y - HORIZON)
    lateral = -1.68
    while lateral <= 1.7:
        near = project(lateral, 0.98)
        far = project(lateral, far_d)
        art.stroke(f"M{far[0]:.1f},{far[1]:.1f} L{near[0]:.1f},{near[1]:.1f}", rgb("#0B0604", 0.9), 3)
        art.stroke(f"M{far[0] + 2:.1f},{far[1]:.1f} L{near[0] + 3:.1f},{near[1]:.1f}", rgb("#4A3019", 0.18), 1)
        lateral += 0.28
    art.fill(rect(-10, TABLE_Y - 1, W + 20, 3), rgb("#4E331B", 0.85))


def light(art):
    art.fill(ellipse(CANDLE_X, 430, 820, 600), Radial([
        (0, rgb("#E89A45", 0.40)), (0.3, rgb("#E08A3A", 0.17)), (0.65, rgb("#C9702C", 0.05)),
        (1, rgb("#C9702C", 0))]))
    art.fill(ellipse(CANDLE_X - 40, 712, 640, 170), Radial([
        (0, rgb("#F2A24E", 0.42)), (0.4, rgb("#E58A3B", 0.16)), (1, rgb("#E58A3B", 0))]))


def card_shading(quad):
    xs, ys = [p[0] for p in quad], [p[1] for p in quad]
    min_x, max_x, min_y, max_y = min(xs), max(xs), min(ys), max(ys)
    cx, cy = sum(xs) / 4, sum(ys) / 4
    dx, dy = CANDLE_X - cx, 500 - cy
    length = math.hypot(dx, dy) or 1
    dx, dy = dx / length, dy / length
    to_rel = lambda x, y: ((x - min_x) / (max_x - min_x), (y - min_y) / (max_y - min_y))
    start = to_rel(cx - dx * (max_x - min_x) / 2, cy - dy * (max_y - min_y) / 2)
    end = to_rel(cx + dx * (max_x - min_x) / 2, cy + dy * (max_y - min_y) / 2)
    return start, end


def cards(art):
    half_w, half_h = 0.12, 0.17
    spread = [
        ((-0.30, 1.46, math.radians(-21)), "down"),
        ((-0.10, 1.30, math.radians(-7)), "circle"),
        ((0.13, 1.24, math.radians(9)), "triangle"),
        ((0.36, 1.33, math.radians(24)), "marks"),
    ]
    ink = rgb("#3A2716", 0.85)
    for card, face in spread:
        cx, cd, _ = card
        sx, sd = cx - CANDLE_PLANE[0], cd - CANDLE_PLANE[1]
        length = math.hypot(sx, sd) or 1
        for offset, alpha in ((0.05, 0.22), (0.022, 0.5)):
            shadow = (cx + sx / length * offset, cd + sd / length * offset, card[2])
            art.fill(poly(card_quad(shadow, half_w, half_h)), rgb("#000000", alpha))

        quad = card_quad(card, half_w, half_h)
        distance = math.hypot(sx, sd)
        lit = max(0.0, min(1.0, 1.15 - distance * 0.9))
        start, end = card_shading(quad)
        if face == "down":
            base = mix(rgb("#2A0F0B"), rgb("#5A2418"), lit)
            art.fill(poly(quad), Linear(start, end, [(0, mix(base, rgb("#000000"), 0.35)), (1, base)]))
            art.stroke(poly(card_quad(card, half_w, half_h, 0.018)), rgb("#8A4A30", 0.55), 1.4)
            for gu in (-0.05, 0.0, 0.05):
                for gv in (-0.1, -0.05, 0.0, 0.05, 0.1):
                    if (round(gu / 0.05) + round(gv / 0.05)) % 2:
                        continue
                    diamond = [card_point(card, gu + du, gv + dv)
                               for du, dv in ((0, -0.022), (0.016, 0), (0, 0.022), (-0.016, 0))]
                    art.fill(poly(diamond), rgb("#7A3624", 0.55))
            continue

        base = mix(rgb("#4A3824"), rgb("#CDB386"), lit)
        art.fill(poly(quad), Linear(start, end, [
            (0, mix(base, rgb("#1A1008"), 0.62)), (0.55, mix(base, rgb("#1A1008"), 0.18)), (1, base)]))
        art.stroke(poly(card_quad(card, half_w, half_h, 0.016)), with_alpha(ink, 0.55), 1.3)
        if face == "circle":
            ring = [card_point(card, 0.045 * math.cos(t / 20 * math.tau), 0.02 + 0.045 * math.sin(t / 20 * math.tau))
                    for t in range(20)]
            art.stroke(poly(ring), ink, 2.2)
            dot = [card_point(card, 0.012 * math.cos(t / 10 * math.tau), 0.02 + 0.012 * math.sin(t / 10 * math.tau))
                   for t in range(10)]
            art.fill(poly(dot), ink)
        elif face == "triangle":
            tri = [card_point(card, u, v) for u, v in ((0, 0.075), (0.055, -0.025), (-0.055, -0.025))]
            art.stroke(poly(tri), ink, 2.2)
            art.stroke(poly([card_point(card, 0, 0.04), card_point(card, 0, -0.005)], close=False), ink, 2)
        else:
            for k in range(3):
                u = -0.03 + k * 0.03
                art.stroke(poly([card_point(card, u, 0.07), card_point(card, u, -0.02)], close=False), ink, 2.4)
            art.stroke(poly([card_point(card, -0.055, 0.0), card_point(card, 0.055, 0.045)], close=False), ink, 2.2)
        for k in range(2):
            pip = [card_point(card, 0.08 - k * 0.022 + 0.008 * math.cos(t / 8 * math.tau),
                              -0.135 + 0.008 * math.sin(t / 8 * math.tau)) for t in range(8)]
            art.fill(poly(pip), with_alpha(ink, 0.7))


def candle(art):
    x, base = CANDLE_X, CANDLE_BASE_Y
    art.fill(ellipse(x - 26, base + 8, 120, 22), rgb("#000000", 0.45))
    art.fill(ellipse(x, base, 76, 18), rgb("#24180F"))
    art.fill(ellipse(x, base - 3, 66, 13), rgb("#3A2818"))
    art.stroke(f"M{x - 66},{base - 3} A66,13 0 0 1 {x + 66},{base - 3}", rgb("#B88A52", 0.55), 1.5)
    top, half = 552, 22
    body = f"M{x - half},{top} L{x - half},{base - 4} A{half},5 0 0 0 {x + half},{base - 4} L{x + half},{top} Z"
    art.fill(body, Linear((0, 0.5), (1, 0.5), [
        (0, rgb("#9C8462")), (0.3, rgb("#E9D9B7")), (0.62, rgb("#CDB58B")), (1, rgb("#7E6648"))]))
    art.fill(body, Linear((0.5, 0), (0.5, 1), [
        (0, rgb("#FFE6B0", 0.6)), (0.3, rgb("#FFE6B0", 0.08)), (1, rgb("#000000", 0.25))]))
    for dx, length in ((-14, 30), (-4, 52), (9, 22)):
        art.fill(f"M{x + dx},{top} L{x + dx},{top + length} A3.5,3.5 0 0 0 {x + dx + 7},{top + length} "
                 f"L{x + dx + 7},{top} Z", rgb("#F2E4C6", 0.75))
    art.fill(ellipse(x, top, half, 5.5), rgb("#F4E6C8"))
    art.fill(ellipse(x, top + 0.5, half - 5, 3.5), rgb("#FFF3D2"))
    art.stroke(f"M{x},{top} Q{x - 1},{top - 12} {x + 2},{top - 22}", rgb("#1E140C"), 2.5)

    art.fill(ellipse(x + 2, 500, 320, 320), Radial([
        (0, rgb("#FFB458", 0.24)), (0.35, rgb("#FFA048", 0.09)), (1, rgb("#FFA048", 0))]))
    art.fill(ellipse(x + 2, 496, 54, 82), glow(rgb("#FFE2A6"), 0.6, 0.18))
    flame_base = top - 30
    art.fill(f"M{x - 9},{flame_base} C{x - 9},{flame_base - 22} {x - 1},{flame_base - 38} {x + 3},{flame_base - 62} "
             f"C{x + 7},{flame_base - 38} {x + 11},{flame_base - 22} {x + 11},{flame_base} "
             f"A10,10 0 0 1 {x - 9},{flame_base} Z",
             Radial([(0, rgb("#FFFDF0")), (0.32, rgb("#FFE7A4")), (0.7, rgb("#FFA845", 0.95)),
                     (1, rgb("#E8742A", 0))], center=(0.5, 0.78), radius=(0.62, 0.6)))
    art.fill(ellipse(x + 1, flame_base + 1, 4, 5.5), rgb("#7F96FF", 0.22))


def atmosphere(art, rng):
    for k in range(2):
        sway = 14 + k * 10
        art.stroke(f"M{CANDLE_X + 3},{440} C{CANDLE_X - sway},{390} {CANDLE_X + sway + 10},{340} {CANDLE_X + 4},{290} "
                   f"C{CANDLE_X - sway - 6},{240} {CANDLE_X + sway},{190} {CANDLE_X - 6},{110}",
                   rgb("#D8C6AC", 0.06 - k * 0.025), 3 + k * 5)
    for _ in range(46):
        dx, dy = rng.gauss(0, 260), rng.gauss(-60, 170)
        radius = rng.uniform(0.9, 2.4)
        art.fill(ellipse(CANDLE_X + dx, 470 + dy, radius, radius), rgb("#FFD9A0", rng.uniform(0.12, 0.45)))


def build():
    rng = random.Random(1987)
    art = Art("Artwork.Inscryption", "Candlelight: original placeholder composition for Inscryption")
    wall(art, rng)
    table(art)
    light(art)
    cards(art)
    candle(art)
    atmosphere(art, rng)
    vignette(art, center=(0.64, 0.5), strength=0.88, radius=(0.72, 0.85))
    return art
