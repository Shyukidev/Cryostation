"""Serializes Art scenes as Avalonia DrawingImage XAML and as SVG previews."""
from artlib import H, W, Linear, Radial, Solid, num, pct, svg_color, xaml_color


def _stops_xaml(stops, pad):
    return "".join(f'{pad}  <GradientStop Offset="{o:.3g}" Color="{xaml_color(c)}" />\n' for o, c in stops)


def _brush_xaml(brush, indent):
    pad = " " * indent
    if isinstance(brush, Linear):
        return (f'{pad}<LinearGradientBrush StartPoint="{pct(brush.start[0])},{pct(brush.start[1])}" '
                f'EndPoint="{pct(brush.end[0])},{pct(brush.end[1])}">\n'
                f'{_stops_xaml(brush.stops, pad)}{pad}</LinearGradientBrush>\n')
    return (f'{pad}<RadialGradientBrush Center="{pct(brush.center[0])},{pct(brush.center[1])}" '
            f'GradientOrigin="{pct(brush.origin[0])},{pct(brush.origin[1])}" '
            f'RadiusX="{pct(brush.radius[0])}" RadiusY="{pct(brush.radius[1])}">\n'
            f'{_stops_xaml(brush.stops, pad)}{pad}</RadialGradientBrush>\n')


def to_xaml(art):
    out = [f"  <!-- {art.description} -->\n",
           f'  <DrawingImage x:Key="{art.key}" Viewbox="0,0,{W},{H}">\n    <DrawingGroup>\n']
    for kind, data, brush, extra in art.ops:
        if kind == "fill":
            geometry = ("F0 " if extra else "F1 ") + data
            if isinstance(brush, Solid):
                out.append(f'      <GeometryDrawing Brush="{xaml_color(brush.color)}" Geometry="{geometry}" />\n')
            else:
                out.append(f'      <GeometryDrawing Geometry="{geometry}">\n        <GeometryDrawing.Brush>\n'
                           f'{_brush_xaml(brush, 10)}        </GeometryDrawing.Brush>\n      </GeometryDrawing>\n')
            continue

        out.append(f'      <GeometryDrawing Geometry="{data}">\n        <GeometryDrawing.Pen>\n')
        if isinstance(brush, Solid):
            out.append(f'          <Pen Brush="{xaml_color(brush.color)}" Thickness="{num(extra)}" '
                       'LineCap="Round" LineJoin="Round" />\n')
        else:
            out.append(f'          <Pen Thickness="{num(extra)}" LineCap="Round" LineJoin="Round">\n'
                       f'            <Pen.Brush>\n{_brush_xaml(brush, 14)}            </Pen.Brush>\n'
                       '          </Pen>\n')
        out.append("        </GeometryDrawing.Pen>\n      </GeometryDrawing>\n")
    out.append("    </DrawingGroup>\n  </DrawingImage>\n")
    return "".join(out)


def to_svg(art):
    defs, body = [], []
    for index, (kind, data, brush, extra) in enumerate(art.ops):
        paint = svg_color(brush.color) if isinstance(brush, Solid) else f"url(#g{index})"
        if not isinstance(brush, Solid):
            stops = "".join(f'<stop offset="{o}" stop-color="{svg_color(c)}"/>' for o, c in brush.stops)
            if isinstance(brush, Linear):
                defs.append(f'<linearGradient id="g{index}" x1="{brush.start[0]}" y1="{brush.start[1]}" '
                            f'x2="{brush.end[0]}" y2="{brush.end[1]}">{stops}</linearGradient>')
            else:
                (cx, cy), (rx, ry), (fx, fy) = brush.center, brush.radius, brush.origin
                transform = f"translate({cx} {cy}) scale(1 {ry / rx}) translate({-cx} {-cy})" if rx != ry else ""
                defs.append(f'<radialGradient id="g{index}" cx="{cx}" cy="{cy}" r="{rx}" fx="{fx}" fy="{fy}" '
                            f'gradientTransform="{transform}">{stops}</radialGradient>')
        if kind == "fill":
            body.append(f'<path d="{data}" fill="{paint}" fill-rule="{"evenodd" if extra else "nonzero"}"/>')
        else:
            body.append(f'<path d="{data}" fill="none" stroke="{paint}" stroke-width="{extra}" '
                        'stroke-linecap="round" stroke-linejoin="round"/>')
    return (f'<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H}" viewBox="0 0 {W} {H}">'
            f'<defs>{"".join(defs)}</defs>{"".join(body)}</svg>')
