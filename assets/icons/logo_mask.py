"""Turn a source logo (logos/<key>.svg|png|ico|jpg) into a flat silhouette: a square float mask, 1 inside the mark.

SVG logos are drawn by a small renderer (paths, basic shapes, groups, transforms, <use>, CSS classes, gradients as
their average colour, strokes) at RES pixels with the non-zero or even-odd rule. Raster logos are read at their
largest size. A colour logo becomes one silhouette: white and near-white parts are knock-outs, and when the picture
is an app tile (an opaque square or rounded square), the tile's own colour is taken as the background, so only the
symbol on it remains. The result is cropped to the mark and centred, keeping its proportions.
"""

import math
import re
import xml.etree.ElementTree as ET
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

RES = 1024
MARGIN = 0.04       # empty border around a drawn source, so gaps and smoothing never meet the canvas edge
LOGOS = Path(__file__).resolve().parent / "logos"

NAMED = {
    "black": (0, 0, 0), "white": (255, 255, 255), "red": (255, 0, 0), "green": (0, 128, 0), "blue": (0, 0, 255),
    "gray": (128, 128, 128), "grey": (128, 128, 128), "orange": (255, 165, 0), "yellow": (255, 255, 0),
    "purple": (128, 0, 128), "silver": (192, 192, 192), "navy": (0, 0, 128), "teal": (0, 128, 128),
}


# ------------------------------------------------------------------------------------------------ svg parsing
def local(tag):
    return tag.rsplit("}", 1)[-1]


def parse_colour(value, current=(0, 0, 0)):
    value = (value or "").strip()
    if not value or value in ("none", "transparent"):
        return None
    if value == "currentColor":
        return current
    if value.startswith("url("):
        return ("url", value[4:value.index(")")].strip().strip("'\"").lstrip("#"))
    if value.startswith("#"):
        digits = value[1:]
        if len(digits) in (3, 4):
            digits = "".join(ch * 2 for ch in digits[:3])
        try:
            return tuple(int(digits[i:i + 2], 16) for i in (0, 2, 4))
        except ValueError:
            return (0, 0, 0)
    match = re.match(r"rgba?\(([^)]*)\)", value)
    if match:
        parts = [p.strip() for p in match.group(1).replace("/", ",").split(",") if p.strip()]
        return tuple(int(float(p[:-1]) * 2.55) if p.endswith("%") else int(float(p)) for p in parts[:3])
    return NAMED.get(value.lower(), (0, 0, 0))


def parse_transform(text):
    matrix = np.identity(3)
    for name, args in re.findall(r"(matrix|translate|scale|rotate|skewX|skewY)\s*\(([^)]*)\)", text or ""):
        v = [float(x) for x in re.findall(r"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?", args)]
        if name == "matrix" and len(v) == 6:
            m = np.array([[v[0], v[2], v[4]], [v[1], v[3], v[5]], [0, 0, 1]])
        elif name == "translate":
            m = np.array([[1, 0, v[0]], [0, 1, v[1] if len(v) > 1 else 0], [0, 0, 1]])
        elif name == "scale":
            m = np.array([[v[0], 0, 0], [0, v[1] if len(v) > 1 else v[0], 0], [0, 0, 1]])
        elif name == "rotate":
            a = math.radians(v[0])
            m = np.array([[math.cos(a), -math.sin(a), 0], [math.sin(a), math.cos(a), 0], [0, 0, 1]])
            if len(v) == 3:
                m = np.array([[1, 0, v[1]], [0, 1, v[2]], [0, 0, 1]]) @ m @ np.array([[1, 0, -v[1]], [0, 1, -v[2]], [0, 0, 1]])
        elif name == "skewX":
            m = np.array([[1, math.tan(math.radians(v[0])), 0], [0, 1, 0], [0, 0, 1]])
        elif name == "skewY":
            m = np.array([[1, 0, 0], [math.tan(math.radians(v[0])), 1, 0], [0, 0, 1]])
        else:
            continue
        matrix = matrix @ m
    return matrix


NUMBER = re.compile(r"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")
COUNTS = {"M": 2, "L": 2, "H": 1, "V": 1, "C": 6, "S": 4, "Q": 4, "T": 2, "A": 7, "Z": 0}


def parse_path(d):
    commands, i, n, command = [], 0, len(d), None

    def skip():
        nonlocal i
        while i < n and d[i] in " \t\r\n,":
            i += 1

    def number():
        nonlocal i
        skip()
        match = NUMBER.match(d, i)
        if not match:
            raise ValueError(f"number expected at {i}")
        i = match.end()
        return float(match.group())

    def flag():
        nonlocal i
        skip()
        value = d[i]
        i += 1
        return float(value)

    while True:
        skip()
        if i >= n:
            break
        if d[i].isalpha():
            command = d[i]
            i += 1
            if command in "Zz":
                commands.append(("Z", []))
                continue
        elif command is None:
            raise ValueError("path data does not start with a command")
        if command.upper() == "A":
            args = [number(), number(), number(), flag(), flag(), number(), number()]
        else:
            args = [number() for _ in range(COUNTS[command.upper()])]
        commands.append((command, args))
        if command == "M":
            command = "L"
        elif command == "m":
            command = "l"
    return commands


def arc_to_points(x0, y0, rx, ry, phi, large, sweep, x1, y1):
    if rx == 0 or ry == 0:
        return [(x1, y1)]
    phi = math.radians(phi)
    cos_p, sin_p = math.cos(phi), math.sin(phi)
    dx, dy = (x0 - x1) / 2, (y0 - y1) / 2
    x1p, y1p = cos_p * dx + sin_p * dy, -sin_p * dx + cos_p * dy
    rx, ry = abs(rx), abs(ry)
    lam = (x1p ** 2) / (rx ** 2) + (y1p ** 2) / (ry ** 2)
    if lam > 1:
        rx, ry = rx * math.sqrt(lam), ry * math.sqrt(lam)
    num = rx * rx * ry * ry - rx * rx * y1p * y1p - ry * ry * x1p * x1p
    den = rx * rx * y1p * y1p + ry * ry * x1p * x1p
    coef = math.sqrt(max(0.0, num / den)) if den else 0.0
    if large == sweep:
        coef = -coef
    cxp, cyp = coef * rx * y1p / ry, -coef * ry * x1p / rx
    cx = cos_p * cxp - sin_p * cyp + (x0 + x1) / 2
    cy = sin_p * cxp + cos_p * cyp + (y0 + y1) / 2

    def angle(ux, uy, vx, vy):
        a = math.atan2(ux * vy - uy * vx, ux * vx + uy * vy)
        return a

    t1 = angle(1, 0, (x1p - cxp) / rx, (y1p - cyp) / ry)
    dt = angle((x1p - cxp) / rx, (y1p - cyp) / ry, (-x1p - cxp) / rx, (-y1p - cyp) / ry)
    if not sweep and dt > 0:
        dt -= 2 * math.pi
    elif sweep and dt < 0:
        dt += 2 * math.pi
    steps = max(4, int(abs(dt) / math.radians(3)))
    points = []
    for k in range(1, steps + 1):
        t = t1 + dt * k / steps
        x, y = rx * math.cos(t), ry * math.sin(t)
        points.append((cos_p * x - sin_p * y + cx, sin_p * x + cos_p * y + cy))
    return points


def bezier(points, scale):
    length = sum(math.dist(points[k], points[k + 1]) for k in range(len(points) - 1)) * scale
    steps = max(6, min(240, int(length / 4)))
    result = []
    for k in range(1, steps + 1):
        t = k / steps
        if len(points) == 4:
            (ax, ay), (bx, by), (cx, cy), (dx, dy) = points
            u = 1 - t
            result.append((u ** 3 * ax + 3 * u * u * t * bx + 3 * u * t * t * cx + t ** 3 * dx,
                           u ** 3 * ay + 3 * u * u * t * by + 3 * u * t * t * cy + t ** 3 * dy))
        else:
            (ax, ay), (bx, by), (cx, cy) = points
            u = 1 - t
            result.append((u * u * ax + 2 * u * t * bx + t * t * cx, u * u * ay + 2 * u * t * by + t * t * cy))
    return result


def path_subpaths(commands, scale):
    """Subpaths as point lists in user units (closed or not)."""
    subpaths, current, x, y, sx, sy = [], [], 0.0, 0.0, 0.0, 0.0
    last_control, last_command = None, ""
    for command, args in commands:
        relative = command.islower()
        upper = command.upper()
        if upper == "Z":
            if current:
                subpaths.append((current, True))
            current, x, y = [], sx, sy
            last_command = "Z"
            continue
        if upper == "M":
            if current:
                subpaths.append((current, False))
            x, y = (x + args[0], y + args[1]) if relative else (args[0], args[1])
            sx, sy = x, y
            current = [(x, y)]
        elif upper == "L":
            x, y = (x + args[0], y + args[1]) if relative else (args[0], args[1])
            current.append((x, y))
        elif upper == "H":
            x = x + args[0] if relative else args[0]
            current.append((x, y))
        elif upper == "V":
            y = y + args[0] if relative else args[0]
            current.append((x, y))
        elif upper in "CS":
            if upper == "C":
                c1 = (x + args[0], y + args[1]) if relative else (args[0], args[1])
                c2 = (x + args[2], y + args[3]) if relative else (args[2], args[3])
                end = (x + args[4], y + args[5]) if relative else (args[4], args[5])
            else:
                c1 = (2 * x - last_control[0], 2 * y - last_control[1]) if last_command in "CS" and last_control else (x, y)
                c2 = (x + args[0], y + args[1]) if relative else (args[0], args[1])
                end = (x + args[2], y + args[3]) if relative else (args[2], args[3])
            if not current:
                current = [(x, y)]
            current += bezier([(x, y), c1, c2, end], scale)
            last_control = c2
            x, y = end
        elif upper in "QT":
            if upper == "Q":
                c1 = (x + args[0], y + args[1]) if relative else (args[0], args[1])
                end = (x + args[2], y + args[3]) if relative else (args[2], args[3])
            else:
                c1 = (2 * x - last_control[0], 2 * y - last_control[1]) if last_command in "QT" and last_control else (x, y)
                end = (x + args[0], y + args[1]) if relative else (args[0], args[1])
            if not current:
                current = [(x, y)]
            current += bezier([(x, y), c1, end], scale)
            last_control = c1
            x, y = end
        elif upper == "A":
            end = (x + args[5], y + args[6]) if relative else (args[5], args[6])
            if not current:
                current = [(x, y)]
            current += arc_to_points(x, y, args[0], args[1], args[2], int(args[3]), int(args[4]), *end)
            x, y = end
        last_command = upper
        if upper not in "CSQT":
            last_control = None
    if current:
        subpaths.append((current, False))
    return subpaths


def ellipse_points(cx, cy, rx, ry):
    return [(cx + rx * math.cos(t), cy + ry * math.sin(t)) for t in np.linspace(0, 2 * math.pi, 180, endpoint=False)]


def rect_points(x, y, w, h, rx, ry):
    if rx <= 0 and ry <= 0:
        return [(x, y), (x + w, y), (x + w, y + h), (x, y + h)]
    rx, ry = min(rx or ry, w / 2), min(ry or rx, h / 2)
    points = []
    for cx, cy, start in ((x + w - rx, y + ry, -90), (x + w - rx, y + h - ry, 0), (x + rx, y + h - ry, 90), (x + rx, y + ry, 180)):
        for k in range(13):
            t = math.radians(start + 90 * k / 12)
            points.append((cx + rx * math.cos(t), cy + ry * math.sin(t)))
    return points


# ------------------------------------------------------------------------------------------------ rasterising
def fill_mask(polygons, evenodd, res=RES):
    edges = [(np.asarray(p, dtype=float), np.roll(np.asarray(p, dtype=float), -1, axis=0)) for p in polygons if len(p) >= 3]
    if not edges:
        return np.zeros((res, res), bool)
    a = np.concatenate([e[0] for e in edges])
    b = np.concatenate([e[1] for e in edges])
    x0, y0, x1, y1 = a[:, 0], a[:, 1], b[:, 0], b[:, 1]
    keep = y0 != y1
    x0, y0, x1, y1 = x0[keep], y0[keep], x1[keep], y1[keep]
    direction = np.where(y1 > y0, 1, -1)
    low, high = np.minimum(y0, y1), np.maximum(y0, y1)
    r0 = np.clip(np.ceil(low - 0.5), 0, res).astype(int)
    r1 = np.clip(np.ceil(high - 0.5), 0, res).astype(int)
    counts = np.maximum(r1 - r0, 0)
    total = int(counts.sum())
    if total == 0:
        return np.zeros((res, res), bool)
    edge = np.repeat(np.arange(len(r0)), counts)
    offsets = np.arange(total) - np.repeat(np.cumsum(counts) - counts, counts)
    rows = r0[edge] + offsets
    yc = rows + 0.5
    x = x0[edge] + (yc - y0[edge]) / (y1[edge] - y0[edge]) * (x1[edge] - x0[edge])
    d = direction[edge]
    order = np.lexsort((x, rows))
    rows, x, d = rows[order], x[order], d[order]
    cumulative = np.cumsum(d)
    starts = np.r_[True, rows[1:] != rows[:-1]]
    group = np.cumsum(starts) - 1
    base = (cumulative - d)[starts]
    winding = cumulative - base[group]
    inside = (winding % 2 != 0) if evenodd else (winding != 0)
    same_row_next = np.r_[rows[1:] == rows[:-1], False]
    chosen = np.flatnonzero(same_row_next & inside)
    xa, xb, rr = x[chosen], x[chosen + 1], rows[chosen]
    ca = np.clip(np.ceil(xa - 0.5), 0, res).astype(int)
    cb = np.clip(np.ceil(xb - 0.5), 0, res).astype(int)
    diff = np.zeros((res, res + 1), np.int32)
    np.add.at(diff, (rr, ca), 1)
    np.add.at(diff, (rr, cb), -1)
    return np.cumsum(diff, axis=1)[:, :res] > 0


def stroke_mask(polylines, width, res=RES):
    image = Image.new("L", (res, res))
    draw = ImageDraw.Draw(image)
    w = max(1, round(width))
    for points, closed in polylines:
        pts = [tuple(p) for p in points] + ([tuple(points[0])] if closed else [])
        if len(pts) >= 2:
            draw.line(pts, fill=255, width=w, joint="curve")
        for px, py in pts:
            draw.ellipse((px - w / 2, py - w / 2, px + w / 2, py + w / 2), fill=255)
    return np.asarray(image) > 127


class Renderer:
    def __init__(self, svg_bytes, viewbox=None):
        self.viewbox = viewbox
        self.root = ET.fromstring(svg_bytes)
        self.ids = {el.get("id"): el for el in self.root.iter() if el.get("id")}
        self.classes = {}
        for el in self.root.iter():
            if local(el.tag) == "style" and el.text:
                for selectors, body in re.findall(r"([^{}]+)\{([^}]*)\}", el.text):
                    props = dict((k.strip(), v.strip()) for k, v in (p.split(":", 1) for p in body.split(";") if ":" in p))
                    for selector in selectors.split(","):
                        selector = selector.strip()
                        if selector.startswith("."):
                            self.classes.setdefault(selector[1:], {}).update(props)
        self.rgb = np.zeros((RES, RES, 3))
        self.alpha = np.zeros((RES, RES))

    def view(self):
        box = self.viewbox or self.root.get("viewBox")
        if box:
            vx, vy, vw, vh = [float(v) for v in re.split(r"[\s,]+", box.strip())]
        else:
            vx, vy = 0.0, 0.0
            vw = float(re.sub(r"[^\d.]", "", self.root.get("width", "24")) or 24)
            vh = float(re.sub(r"[^\d.]", "", self.root.get("height", "24")) or 24)
        scale = RES * (1 - 2 * MARGIN) / max(vw, vh)
        return np.array([[scale, 0, -vx * scale + (RES - vw * scale) / 2], [0, scale, -vy * scale + (RES - vh * scale) / 2], [0, 0, 1]])

    def style(self, el, inherited):
        style = dict(inherited)
        for name in ("fill", "fill-rule", "stroke", "stroke-width", "opacity", "fill-opacity", "display", "visibility", "color"):
            if el.get(name) is not None:
                style[name] = el.get(name)
        for cls in (el.get("class") or "").split():
            style.update(self.classes.get(cls, {}))
        for part in (el.get("style") or "").split(";"):
            if ":" in part:
                k, v = part.split(":", 1)
                style[k.strip()] = v.strip()
        style["opacity"] = str(float(inherited.get("opacity", 1)) * float(el.get("opacity", 1) if el.get("opacity") else 1)) \
            if el.get("opacity") else inherited.get("opacity", "1")
        return style

    def resolve(self, colour):
        if isinstance(colour, tuple) and colour and colour[0] == "url":
            gradient = self.ids.get(colour[1])
            seen = 0
            while gradient is not None and not [s for s in gradient if local(s.tag) == "stop"] and seen < 5:
                href = gradient.get("{http://www.w3.org/1999/xlink}href") or gradient.get("href")
                gradient = self.ids.get(href.lstrip("#")) if href else None
                seen += 1
            if gradient is None:
                return (0, 0, 0)
            stops = []
            for stop in gradient:
                if local(stop.tag) != "stop":
                    continue
                value = stop.get("stop-color")
                for part in (stop.get("style") or "").split(";"):
                    if part.strip().startswith("stop-color"):
                        value = part.split(":", 1)[1]
                stops.append(parse_colour(value or "#000"))
            stops = [s for s in stops if isinstance(s, tuple) and len(s) == 3 and s[0] != "url"]
            return tuple(int(sum(c[k] for c in stops) / len(stops)) for k in range(3)) if stops else (0, 0, 0)
        return colour

    def paint(self, mask, colour, opacity):
        if colour is None or not mask.any():
            return
        a = opacity
        self.rgb[mask] = np.array(colour) * a + self.rgb[mask] * (1 - a)
        self.alpha[mask] = a + self.alpha[mask] * (1 - a)

    def shape(self, el, matrix, style):
        tag = local(el.tag)
        get = lambda name, default=0.0: float(re.sub(r"[^\d.eE+-]", "", el.get(name, str(default))) or default)
        if tag == "path":
            commands = parse_path(el.get("d", ""))
            scale = math.sqrt(abs(np.linalg.det(matrix[:2, :2])))
            subpaths = path_subpaths(commands, scale)
        elif tag == "circle":
            subpaths = [(ellipse_points(get("cx"), get("cy"), get("r"), get("r")), True)]
        elif tag == "ellipse":
            subpaths = [(ellipse_points(get("cx"), get("cy"), get("rx"), get("ry")), True)]
        elif tag == "rect":
            subpaths = [(rect_points(get("x"), get("y"), get("width"), get("height"), get("rx"), get("ry")), True)]
        elif tag in ("polygon", "polyline"):
            values = [float(v) for v in NUMBER.findall(el.get("points", ""))]
            subpaths = [(list(zip(values[0::2], values[1::2])), tag == "polygon")]
        else:
            return
        transformed = []
        for points, closed in subpaths:
            p = np.asarray(points, dtype=float)
            if len(p) == 0:
                continue
            q = (matrix @ np.c_[p, np.ones(len(p))].T).T[:, :2]
            transformed.append((q, closed))
        current = parse_colour(style.get("color", "#000")) or (0, 0, 0)
        opacity = float(style.get("opacity", 1)) * float(style.get("fill-opacity", 1))
        fill = self.resolve(parse_colour(style.get("fill", "#000"), current))
        if fill is not None and tag != "polyline":
            mask = fill_mask([q for q, _ in transformed], style.get("fill-rule", "nonzero") == "evenodd")
            self.paint(mask, fill, opacity)
        stroke = self.resolve(parse_colour(style.get("stroke", "none"), current))
        if stroke is not None:
            width = float(re.sub(r"[^\d.]", "", style.get("stroke-width", "1")) or 1)
            width *= math.sqrt(abs(np.linalg.det(matrix[:2, :2])))
            self.paint(stroke_mask(transformed, width), stroke, float(style.get("opacity", 1)))

    def walk(self, el, matrix, style):
        tag = local(el.tag)
        if tag in ("defs", "clipPath", "mask", "symbol", "title", "desc", "style", "metadata", "linearGradient",
                   "radialGradient", "pattern", "filter", "text"):
            return
        style = self.style(el, style)
        if style.get("display") == "none" or style.get("visibility") == "hidden":
            return
        matrix = matrix @ parse_transform(el.get("transform"))
        if tag == "use":
            href = (el.get("{http://www.w3.org/1999/xlink}href") or el.get("href") or "").lstrip("#")
            target = self.ids.get(href)
            if target is not None:
                offset = np.array([[1, 0, float(el.get("x", 0))], [0, 1, float(el.get("y", 0))], [0, 0, 1]])
                children = list(target) if local(target.tag) == "symbol" else [target]
                for child in children:
                    self.walk(child, matrix @ offset, style)
            return
        if tag in ("svg", "g", "a", "switch"):
            for child in el:
                self.walk(child, matrix, style)
            return
        self.shape(el, matrix, style)

    def render(self):
        self.walk(self.root, self.view(), {"fill": "#000", "opacity": "1"})
        return self.rgb, self.alpha


# ------------------------------------------------------------------------------------------------ silhouettes
def raster_rgba(path):
    image = Image.open(path)
    if path.suffix.lower() == ".ico" and "sizes" in image.info:
        image.size = max(image.info["sizes"])
    image = image.convert("RGBA")
    scale = RES * (1 - 2 * MARGIN) / max(image.size)
    image = image.resize((max(1, round(image.width * scale)), max(1, round(image.height * scale))), Image.Resampling.LANCZOS)
    canvas = Image.new("RGBA", (RES, RES))
    canvas.paste(image, ((RES - image.width) // 2, (RES - image.height) // 2))
    data = np.asarray(canvas).astype(float)
    return data[:, :, :3], data[:, :, 3] / 255


# How a logo becomes a silhouette when the automatic reading is wrong for it:
#   dark      every opaque part that is not white
#   dominant  only the logo's main colour (the other colours are gaps between its parts)
#   darker    the darker of the logo's two main colours (the lighter one is a cut-out)
#   holes     the logo is a tile with its symbol cut out of it: the symbol is the enclosed holes
#   flood     an app icon on a shaded background: the background is what floods in from the edges
#   colour    only the parts near this colour (the logo drawn over a picture in an app icon)
#   viewbox   draw only this part of the SVG (a symbol next to a wordmark)
#   seams     False keeps a multi-colour logo in one piece (its colours are shading, not parts)
#   island    drop separate pieces smaller than this share of the logo (default 0.004)
OVERRIDES = {
    "box": {"mode": "holes"},
    "filebase": {"mode": "dark"},
    "idrive-e2": {"mode": "colour", "colour": (237, 62, 62)},   # the red padlock, not the cloud behind it
    "iptime-webdav": {"island": 0.0003},          # keep the dot of the i
    "synology-c2": {"seams": False},
    "yandex-disk": {"mode": "flood"},
}

SEAM = 0.011        # half the width of the gap between parts of different colours, as a share of RES
MERGE = 70          # colours closer than this (RGB distance) are one part
MIN_SHARE = 0.03    # a colour must cover this share of the mark to be a part


def luminance(rgb):
    return (0.2126 * rgb[..., 0] + 0.7152 * rgb[..., 1] + 0.0722 * rgb[..., 2]) / 255


def main_colours(rgb, opaque):
    colours = (rgb[opaque] // 24).astype(int)
    keys = colours[:, 0] * 10000 + colours[:, 1] * 100 + colours[:, 2]
    values, counts = np.unique(keys, return_counts=True)
    order = np.argsort(counts)[::-1]
    return [rgb[opaque][keys == values[k]].mean(axis=0) for k in order[:2]], counts[order] / counts.sum()


def enclosed_holes(opaque):
    image = Image.fromarray(np.where(opaque, 255, 0).astype(np.uint8))
    padded = Image.new("L", (image.width + 2, image.height + 2), 0)
    padded.paste(image, (1, 1))
    ImageDraw.floodfill(padded, (0, 0), 128)
    outside = np.asarray(padded)[1:-1, 1:-1] == 128
    return ~opaque & ~outside


def mark_region(rgb, alpha, mode=None, colour=None):
    """The pixels that belong to the mark: white knocks out; an app tile's own colour is the background."""
    opaque = alpha > 0.5
    if not opaque.any():
        return opaque
    lum = luminance(rgb)
    (dominant, *rest), shares = main_colours(rgb, opaque)
    distance = np.sqrt(((rgb - dominant) ** 2).sum(axis=2))
    if mode == "dark":
        return opaque & (lum < 0.86)
    if mode == "dominant":
        return opaque & (distance < 60)
    if mode == "darker" and rest:
        return opaque & (lum < (luminance(dominant) + luminance(rest[0])) / 2)
    if mode == "holes":
        return enclosed_holes(opaque)
    if mode == "flood":
        return opaque & ~flooded_background(rgb, opaque)
    if mode == "colour":
        return opaque & (np.sqrt(((rgb - np.array(colour)) ** 2).sum(axis=2)) < 90)
    ys, xs = np.nonzero(opaque)
    x0, x1, y0, y1 = xs.min(), xs.max(), ys.min(), ys.max()
    span = max(x1 - x0, y1 - y0) + 1
    fill_ratio = opaque.sum() / (span * span)
    other = opaque & (distance > 60)
    other_share = other.sum() / opaque.sum()
    if fill_ratio > 0.6 and 0.02 < other_share < 0.6:
        oy, ox = np.nonzero(other)
        margin = 0.04 * span
        if ox.min() > x0 + margin and ox.max() < x1 - margin and oy.min() > y0 + margin and oy.max() < y1 - margin:
            return other                           # an app tile: the symbol is what differs from the tile
    if (lum[opaque] > 0.86).mean() > 0.97:
        return opaque                              # a white mark drawn for dark backgrounds
    return opaque & (lum < 0.86)


def flooded_background(rgb, opaque, tolerance=56):
    """The background of an app icon: everything reached from the icon's border through similar colours, plus
    the enclosed areas of that same colour (the counters of letters)."""
    marker = (1, 254, 3)
    work = Image.fromarray(np.clip(rgb, 0, 255).astype(np.uint8)).copy()
    ys, xs = np.nonzero(opaque)
    x0, x1, y0, y1 = xs.min() + 3, xs.max() - 3, ys.min() + 3, ys.max() - 3
    seeds = [(x, y) for x in range(x0, x1 + 1, 32) for y in (y0, y1)] + [(x, y) for y in range(y0, y1 + 1, 32) for x in (x0, x1)]
    pixels = work.load()
    for seed in seeds:
        if pixels[seed] != marker:
            ImageDraw.floodfill(work, seed, marker, thresh=tolerance)
    background = (np.asarray(work) == marker).all(axis=2) | ~opaque
    if (background & opaque).any():
        mean = rgb[background & opaque].mean(axis=0)
        spread = np.sqrt(((rgb[background & opaque] - mean) ** 2).sum(axis=1)).mean()
        background |= np.sqrt(((rgb - mean) ** 2).sum(axis=2)) < max(24.0, spread * 1.2)
    return background


def part_colours(rgb, mark):
    """The colours of the mark's parts: frequent colours, near ones merged, rare ones (edges, shading) dropped."""
    colours = rgb[mark]
    keys = (colours // 16).astype(int)
    keys = keys[:, 0] * 65536 + keys[:, 1] * 256 + keys[:, 2]
    values, inverse, counts = np.unique(keys, return_inverse=True, return_counts=True)
    centres = []
    for index in np.argsort(counts)[::-1][:24]:
        colour = colours[inverse == index].mean(axis=0)
        share = counts[index] / len(colours)
        for centre in centres:
            if np.sqrt(((centre[0] - colour) ** 2).sum()) < MERGE:
                centre[1] += share
                break
        else:
            centres.append([colour, share])
    return [c for c, share in centres if share >= MIN_SHARE]


def dilate(mask, radius):
    """Grows a mask by radius pixels (an octagon: alternating 8- and 4-neighbour steps). The mask is padded, so
    nothing wraps around from one edge of the picture to the other."""
    out = np.pad(mask, radius + 1)
    for step in range(radius):
        grown = out.copy()
        shifts = ((1, 0), (-1, 0), (0, 1), (0, -1)) if step % 2 else ((1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1))
        for dy, dx in shifts:
            grown |= np.roll(out, (dy, dx), axis=(0, 1))
        out = grown
    return out[radius + 1:-(radius + 1), radius + 1:-(radius + 1)]


def erode(mask, radius):
    return ~dilate(~mask, radius)


def rounded(mask, radius):
    """Smooths an outline: a blur of the given radius, cut at half. Thin slivers narrower than the radius vanish."""
    if radius <= 0 or not mask.any():
        return mask
    image = Image.fromarray(np.where(mask, 255, 0).astype(np.uint8)).filter(ImageFilter.GaussianBlur(radius))
    return np.asarray(image) > 127


def remove_specks(mark, min_share=0.004):
    """Drops islands smaller than min_share of the mark: stray pixels of a background or of anti-aliasing."""
    total = int(mark.sum())
    if not total:
        return mark
    cleaned = dilate(erode(mark, 2), 2) & mark          # specks a few pixels wide go first, cheaply
    work = Image.fromarray(np.where(cleaned, 255, 0).astype(np.uint8)).copy()   # a writable copy for floodfill
    keep = np.zeros_like(mark)
    for value in range(1, 400):
        remaining = np.asarray(work) == 255
        if not remaining.any():
            break
        y, x = np.argwhere(remaining)[0]
        fill = 1 + value % 250
        ImageDraw.floodfill(work, (int(x), int(y)), fill)
        island = np.asarray(work) == fill
        if island.sum() >= total * min_share:
            keep |= island
        work = Image.fromarray(np.where(island, 0, np.asarray(work)).astype(np.uint8)).copy()
    return keep


def merge_gradients(rgb, mark, label, count, step=6.0):
    """Joins colours that blend into each other (a gradient is one part): where two colours meet with only small
    colour steps between neighbouring pixels, they are the same part; a real edge between parts is a sharp step."""
    parent = list(range(count))

    def find(i):
        while parent[i] != i:
            i = parent[i]
        return i

    steps = {}
    inside = erode(mark, max(2, round(RES * 0.008)))     # away from the outline and its anti-aliased fringe
    for dy, dx in ((0, 1), (1, 0)):
        neighbour = np.roll(label, (-dy, -dx), axis=(0, 1))
        both = inside & np.roll(inside, (-dy, -dx), axis=(0, 1)) & (label != neighbour)
        if not both.any():
            continue
        diff = np.sqrt(((rgb - np.roll(rgb, (-dy, -dx), axis=(0, 1))) ** 2).sum(axis=2))[both]
        a, b = label[both], neighbour[both]
        for i in range(count):
            for j in range(i + 1, count):
                chosen = ((a == i) & (b == j)) | ((a == j) & (b == i))
                if chosen.any():
                    steps.setdefault((i, j), []).append(diff[chosen])
    for (i, j), values in steps.items():
        values = np.concatenate(values)
        if len(values) > 20 and (values < step).mean() > 0.5:
            parent[find(j)] = find(i)
    roots = np.array([find(i) for i in range(count)])
    return roots[label]


def front_to_back(parts):
    """Orders parts as they overlap in the logo. Where two parts meet, the one in front bulges into the other (a
    circle laid over a shape bites into it), so around their shared edge the front part fills less of a small disc
    than the part behind it. Parts that win more of these comparisons come first; ties go to the smaller part."""
    radius = max(2, round(RES * 0.04))
    local = [np.asarray(Image.fromarray(np.where(m, 255, 0).astype(np.uint8)).filter(ImageFilter.BoxBlur(radius))) / 255
             for m in parts]
    near = [dilate(m, 3) for m in parts]
    wins = [0] * len(parts)
    for i in range(len(parts)):
        for j in range(i + 1, len(parts)):
            edge = near[i] & near[j]
            if edge.sum() < 20:
                continue
            fi, fj = local[i][edge].mean(), local[j][edge].mean()
            if abs(fi - fj) > 0.04:
                wins[i if fi < fj else j] += 1
    order = sorted(range(len(parts)), key=lambda k: (-wins[k], parts[k].sum()))
    return [parts[k] for k in order]


def separate_parts(rgb, mark):
    """Keeps the parts of a multi-colour logo apart, as the logo does with its colours.

    Each colour becomes one part with a smoothed outline (colours that blend into each other are one part). The parts
    are stacked as in the logo (front_to_back): a front part keeps its whole shape, and every part behind it is cut
    back by an even gap that follows the front part's outline, so the gaps are as clean as the outlines themselves."""
    centres = part_colours(rgb, mark)
    if len(centres) < 2:
        return mark
    distances = np.stack([np.sqrt(((rgb - c) ** 2).sum(axis=2)) for c in centres])
    label = merge_gradients(rgb, mark, distances.argmin(axis=0), len(centres))
    smoothing = RES * 0.006
    parts = []
    for index in np.unique(label[mark]):
        part = remove_specks(rounded(mark & (label == index), smoothing), 0.01)
        if part.sum() > mark.sum() * 0.01:
            parts.append(part)
    if len(parts) < 2:
        return mark
    parts = front_to_back(parts)
    gap = max(2, round(RES * SEAM * 2))
    result = np.zeros_like(mark)
    occupied = np.zeros_like(mark)
    for part in parts:
        piece = part & ~dilate(occupied, gap) if occupied.any() else part
        # what is left of a part behind others is smoothed again, so no hairline slivers remain between gaps
        result |= remove_specks(rounded(piece, smoothing), 0.015) & piece if occupied.any() else piece
        occupied |= part
    return result


def silhouette(rgb, alpha, mode=None, seams=True, island=0.004, colour=None):
    """1 inside the mark; parts of different colours are kept apart by an even gap."""
    mark = remove_specks(mark_region(rgb, alpha, mode, colour), island)
    if seams and mode != "holes" and mark.any():
        mark = separate_parts(rgb, mark)
    return remove_specks(rounded(mark, RES * 0.002), island).astype(float)


def smooth(mask, source_pixels):
    """Rounds the stair steps of a mask upscaled from a small raster."""
    if source_pixels >= 400:
        return mask
    radius = RES / source_pixels * 0.45
    image = Image.fromarray((mask * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(radius))
    return (np.asarray(image) > 127).astype(float)


def centred(mask):
    ys, xs = np.nonzero(mask > 0.5)
    if len(xs) == 0:
        return mask
    crop = mask[ys.min():ys.max() + 1, xs.min():xs.max() + 1]
    h, w = crop.shape
    side = max(h, w)
    out = np.zeros((side, side))
    out[(side - h) // 2:(side - h) // 2 + h, (side - w) // 2:(side - w) // 2 + w] = crop
    image = Image.fromarray((out * 255).astype(np.uint8)).resize((RES, RES), Image.Resampling.LANCZOS)
    return np.asarray(image).astype(float) / 255


def load(key):
    """The key's silhouette, RES x RES, the mark touching the edges on its longer side."""
    path = next(p for p in LOGOS.glob(f"{key}.*") if p.suffix.lower() in (".svg", ".png", ".ico", ".jpg"))
    override = OVERRIDES.get(key, {})
    if path.suffix.lower() == ".svg":
        rgb, alpha = Renderer(path.read_bytes(), override.get("viewbox")).render()
        mask = silhouette(rgb, alpha, override.get("mode"), override.get("seams", True), override.get("island", 0.004), override.get("colour"))
    else:
        image = Image.open(path)
        source = max(image.info.get("sizes", [image.size]))[0] if path.suffix.lower() == ".ico" else max(image.size)
        rgb, alpha = raster_rgba(path)
        mask = smooth(silhouette(rgb, alpha, override.get("mode"), override.get("seams", True), override.get("island", 0.004), override.get("colour")), source)
    return centred(mask)
