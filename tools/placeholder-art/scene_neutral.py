"""Neutral: midnight-navy surface with a faint ice crystal, used when a game has no artwork."""
import math

from artlib import Art, H, Linear, W, ellipse, glow, poly, rect, rgb, vignette

ICE = "#6CCBFF"
CYAN = "#7FE6F7"
VIOLET = "#A99CFF"
CX, CY = 800, 500


def hexagon(radius):
    return [(CX + radius * math.cos(math.radians(90 + 60 * k)),
             CY + radius * math.sin(math.radians(90 + 60 * k))) for k in range(6)]


def build():
    art = Art("Artwork.Neutral", "Neutral: fallback artwork for games without a placeholder or licensed art")
    art.fill(rect(0, 0, W, H), Linear((0.2, 0), (0.8, 1), [(0, rgb("#0E1730")), (1, rgb("#060A14"))]))
    hairlines = " ".join(f"M{x},{0} L{x - H},{H}" for x in range(0, W + H, 28))
    art.stroke(hairlines, rgb("#9CC8FF", 0.02), 1)
    art.fill(ellipse(CX, 520, 760, 520), glow(rgb(ICE), 0.12, 0.04))
    art.fill(ellipse(260, 940, 640, 420), glow(rgb(VIOLET), 0.09, 0.03))

    outer = hexagon(360)
    art.stroke(poly(outer), rgb(ICE, 0.16), 2)
    art.stroke(poly(hexagon(300)), rgb(ICE, 0.06), 1.5)
    art.stroke(" ".join(poly([(CX, CY), point], close=False) for point in outer), rgb(ICE, 0.035), 1)

    # Central quartz column: a lit right face, a dimmer left face and a shallow terminal cap.
    top, bottom, cap = (CX, 384), (CX, 616), (CX, 452)
    upper_left, upper_right = (CX - 44, 432), (CX + 44, 432)
    lower_left, lower_right = (CX - 44, 568), (CX + 44, 568)
    art.fill(poly([top, upper_right, cap]), rgb(CYAN, 0.14))
    art.fill(poly([top, cap, upper_left]), rgb(ICE, 0.08))
    art.fill(poly([cap, upper_right, lower_right, bottom]), rgb(CYAN, 0.07))
    art.fill(poly([cap, bottom, lower_left, upper_left]), rgb(ICE, 0.035))
    art.stroke(poly([top, upper_right, lower_right, bottom, lower_left, upper_left]), rgb(CYAN, 0.24), 2)
    art.stroke(poly([upper_left, cap, upper_right], close=False) + " " + poly([cap, bottom], close=False),
               rgb(CYAN, 0.12), 1.5)
    vignette(art, strength=0.7)
    return art
