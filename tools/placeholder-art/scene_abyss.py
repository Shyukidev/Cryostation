"""Abyss: a first-person corridor of receding gothic arches lit by cold light at the far end.

Original atmosphere study used as the Shadow Tower Abyss placeholder. It deliberately contains
no characters, creatures, logos or official art from the game.
"""
import math
import random

from artlib import Art, H, Linear, W, ellipse, glow, mix, poly, rect, rgb, vignette

VP = (820, 548)
SCALE = 800
RINGS = 10
FALLOFF = 0.74
DEPTH = 0.9
SPRING, FLOOR, CENTER_OFFSET, THICKNESS = -0.2, 0.62, 0.25, 0.16
STONE, FOG = rgb("#0A0F11"), rgb("#6FB3AE")


def to_screen(points, scale):
    return [(VP[0] + x * scale * SCALE, VP[1] + y * scale * SCALE) for x, y in points]


def arch_curve(inset, steps=14):
    """Points of the pointed arch from the left spring point over the apex to the right one."""
    radius = 1 + CENTER_OFFSET - inset
    apex_angle = math.acos(-CENTER_OFFSET / radius)
    left = [(CENTER_OFFSET + radius * math.cos(math.pi - (math.pi - apex_angle) * k / steps),
             SPRING - radius * math.sin(math.pi - (math.pi - apex_angle) * k / steps)) for k in range(steps + 1)]
    right = [(-x, y) for x, y in reversed(left[:-1])]
    return left + right


def arch_contour(inset):
    half = 1 - inset
    return [(-half, FLOOR)] + arch_curve(inset) + [(half, FLOOR)]


def scale_of(index):
    return FALLOFF ** index


def tone(depth, base, spread, power):
    return mix(STONE, FOG, base + spread * depth ** power)


def section(art, near_scale, far_scale, depth):
    """Walls, vault and floor between the back of one arch and the front of the next."""
    wall_near, wall_far = tone(depth, 0.03, 0.32, 1.6), tone(min(1, depth + 0.1), 0.05, 0.42, 1.6)
    for side in (-1, 1):
        quad = (to_screen([(side, SPRING), (side, FLOOR)], near_scale)
                + to_screen([(side, FLOOR), (side, SPRING)], far_scale))
        start, end = ((0, 0.5), (1, 0.5)) if side < 0 else ((1, 0.5), (0, 0.5))
        art.fill(poly(quad), Linear(start, end, [(0, wall_near), (1, wall_far)]))
    vault = to_screen(arch_curve(0), near_scale) + list(reversed(to_screen(arch_curve(0), far_scale)))
    art.fill(poly(vault), Linear((0.5, 0), (0.5, 1), [
        (0, tone(depth, 0.01, 0.2, 1.8)), (1, tone(depth, 0.04, 0.34, 1.6))]))
    floor = to_screen([(-1, FLOOR), (1, FLOOR)], near_scale) + to_screen([(1, FLOOR), (-1, FLOOR)], far_scale)
    art.fill(poly(floor), Linear((0.5, 1), (0.5, 0), [
        (0, tone(depth, 0.02, 0.3, 1.5)), (1, tone(min(1, depth + 0.1), 0.06, 0.46, 1.4))]))


def ring(art, scale, depth):
    inner_front = to_screen(arch_contour(THICKNESS), scale)
    inner_back = to_screen(arch_contour(THICKNESS), scale * DEPTH)
    art.fill(poly(inner_front) + " " + poly(inner_back), tone(depth, 0.1, 0.55, 1.3), even_odd=True)
    face = poly(to_screen(arch_contour(0), scale)) + " " + poly(inner_front)
    art.fill(face, tone(depth, 0.02, 0.5, 1.9), even_odd=True)
    art.stroke(poly(inner_front[1:-1], close=False), rgb("#9BE6DC", 0.05 + 0.45 * depth ** 1.4),
               max(1.0, 3.2 * scale))
    art.stroke(poly(to_screen(arch_contour(0), scale)[1:-1], close=False), rgb("#000000", 0.45),
               max(1.0, 4 * scale))


def build():
    rng = random.Random(1997)
    art = Art("Artwork.ShadowTowerAbyss", "Abyss: original placeholder composition for Shadow Tower Abyss")
    art.fill(rect(0, 0, W, H), rgb("#05080A"))
    far = scale_of(RINGS - 1) * DEPTH
    opening = to_screen(arch_contour(THICKNESS), far)
    art.fill(poly(opening), rgb("#BFEDE4"))
    art.fill(ellipse(VP[0], VP[1] - 10, 110, 150), glow(rgb("#F4FFFC"), 1.0, 0.75))

    for index in range(RINGS - 1, -1, -1):
        depth = index / (RINGS - 1)
        if index < RINGS - 1:
            section(art, scale_of(index) * DEPTH, scale_of(index + 1), depth)
        ring(art, scale_of(index), depth)

    floor_near, floor_far = 1.35, scale_of(RINGS - 1) * DEPTH
    for lateral in (-0.66, -0.33, 0.0, 0.33, 0.66):
        near = to_screen([(lateral, FLOOR)], floor_near)[0]
        far_point = to_screen([(lateral, FLOOR)], floor_far)[0]
        art.stroke(poly([near, far_point], close=False), rgb("#000000", 0.4), 2)
    for index in range(RINGS - 1):
        scale = math.sqrt(scale_of(index) * DEPTH * scale_of(index + 1))
        left, right = to_screen([(-1, FLOOR), (1, FLOOR)], scale)
        art.stroke(poly([left, right], close=False), rgb("#000000", 0.35), max(1, 2.5 * scale))

    art.fill(ellipse(VP[0], VP[1] + 60, 300, 46), glow(rgb("#A6EEE4"), 0.32, 0.1))
    art.fill(ellipse(VP[0], VP[1] - 20, 620, 470), glow(rgb("#7CCAC2"), 0.2, 0.06))
    for spread, alpha in ((0, 0.07), (26, 0.05), (56, 0.035)):
        shaft = [(470 - spread, -40), (640 + spread, -40), (1000 + spread, 760), (700 - spread, 790)]
        art.fill(poly(shaft), Linear((0.3, 0), (0.6, 1), [
            (0, rgb("#B8EEE6", alpha)), (0.6, rgb("#B8EEE6", alpha / 3)), (1, rgb("#B8EEE6", 0))]))
    art.fill(rect(0, 560, W, 260), Linear((0.5, 0), (0.5, 1), [
        (0, rgb("#3B6466", 0)), (0.45, rgb("#3B6466", 0.2)), (1, rgb("#3B6466", 0))]))
    for _ in range(36):
        t = rng.random()
        x = 560 + t * 300 + rng.uniform(-90, 90)
        y = -20 + t * 780 + rng.uniform(-20, 20)
        radius = rng.uniform(0.8, 2.2)
        art.fill(ellipse(x, y, radius, radius), rgb("#D8FFF8", rng.uniform(0.15, 0.5)))
    vignette(art, center=(0.51, 0.54), strength=0.94, radius=(0.7, 0.78))
    return art
