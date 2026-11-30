"""Generate Drivio's interface icons (actions and states) for the WPF and the Avalonia clients.

Every icon is an original drawing on a 24 x 24 grid: 2-unit strokes with round ends, 3-unit corner radii, the live
area inside 2..22. The drawings are built from a few primitives (capsules for strokes, rings, arcs, rounded
rectangles, polygons) and written as filled path geometry (non-zero fill, holes wound the other way), so both
clients draw them with their existing fill-based icon controls. Keys are "Icon.<Name>"; the names follow the ones
the clients already ask for.

Outputs:
  ../../ui/Icons.axaml                                (Avalonia StreamGeometry resources)
  ../../engine/src/Drivio.App/Themes/Icons.xaml       (WPF Geometry resources)
  .artifacts/icons-rework/ui-icons-preview.html       (every icon at 16, 20, 24 and 48 px, light and dark)

Run:  python render_ui_icons.py
"""

import math
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
PREVIEW = ROOT / ".artifacts" / "icons-rework" / "ui-icons-preview.html"   # local check sheet, not shipped
W = 2.0          # stroke width
R = W / 2


def f(value):
    text = f"{value:.2f}".rstrip("0").rstrip(".")
    return "0" if text in ("-0", "") else text


def pt(x, y):
    return f"{f(x)},{f(y)}"


def area(points):
    return 0.5 * sum(x0 * y1 - x1 * y0 for (x0, y0), (x1, y1) in zip(points, points[1:] + points[:1]))


# --------------------------------------------------------------------------------------------- primitives
def polygon(points, hole=False):
    points = list(points)
    clockwise = area(points) > 0
    if clockwise == hole:
        points.reverse()
    return "M" + " L".join(pt(x, y) for x, y in points) + " Z"


def circle(cx, cy, r, hole=False):
    sweep = 0 if hole else 1
    return (f"M{pt(cx - r, cy)} A{f(r)},{f(r)} 0 1,{sweep} {pt(cx + r, cy)} "
            f"A{f(r)},{f(r)} 0 1,{sweep} {pt(cx - r, cy)} Z")


def ring(cx, cy, r, w=W):
    return circle(cx, cy, r + w / 2) + " " + circle(cx, cy, r - w / 2, hole=True)


def ellipse(cx, cy, rx, ry, hole=False):
    sweep = 0 if hole else 1
    return (f"M{pt(cx - rx, cy)} A{f(rx)},{f(ry)} 0 1,{sweep} {pt(cx + rx, cy)} "
            f"A{f(rx)},{f(ry)} 0 1,{sweep} {pt(cx - rx, cy)} Z")


def ellipse_ring(cx, cy, rx, ry, w=W):
    return ellipse(cx, cy, rx + w / 2, ry + w / 2) + " " + ellipse(cx, cy, rx - w / 2, ry - w / 2, hole=True)


def capsule(p1, p2, r=R, hole=False):
    (x1, y1), (x2, y2) = p1, p2
    length = math.hypot(x2 - x1, y2 - y1)
    if length < 1e-6:
        return circle(x1, y1, r, hole)
    nx, ny = -(y2 - y1) / length * r, (x2 - x1) / length * r
    quad = [(x1 + nx, y1 + ny), (x2 + nx, y2 + ny), (x2 - nx, y2 - ny), (x1 - nx, y1 - ny)]
    if (area(quad) < 0) != hole:
        nx, ny = -nx, -ny
    a, b, c, d = (x1 + nx, y1 + ny), (x2 + nx, y2 + ny), (x2 - nx, y2 - ny), (x1 - nx, y1 - ny)
    sweep = 0 if hole else 1
    return (f"M{pt(*a)} L{pt(*b)} A{f(r)},{f(r)} 0 0,{sweep} {pt(*c)} L{pt(*d)} "
            f"A{f(r)},{f(r)} 0 0,{sweep} {pt(*a)} Z")


def line(*points, w=W, hole=False):
    return " ".join(capsule(a, b, w / 2, hole) for a, b in zip(points, points[1:]))


def arc(cx, cy, r, start, end, w=W):
    """A stroked arc with round ends, clockwise from start to end (degrees, 0 = right, 90 = down)."""
    if end < start:
        end += 360
    outer, inner, cap = r + w / 2, r - w / 2, w / 2

    def on(radius, angle):
        a = math.radians(angle)
        return cx + radius * math.cos(a), cy + radius * math.sin(a)

    large = 1 if end - start > 180 else 0
    o0, o1, i1, i0 = on(outer, start), on(outer, end), on(inner, end), on(inner, start)
    return (f"M{pt(*o0)} A{f(outer)},{f(outer)} 0 {large},1 {pt(*o1)} A{f(cap)},{f(cap)} 0 0,1 {pt(*i1)} "
            f"A{f(inner)},{f(inner)} 0 {large},0 {pt(*i0)} A{f(cap)},{f(cap)} 0 0,1 {pt(*o0)} Z")


def rrect(x, y, w, h, r, hole=False):
    r = min(r, w / 2, h / 2)
    if not hole:
        return (f"M{pt(x + r, y)} H{f(x + w - r)} A{f(r)},{f(r)} 0 0,1 {pt(x + w, y + r)} V{f(y + h - r)} "
                f"A{f(r)},{f(r)} 0 0,1 {pt(x + w - r, y + h)} H{f(x + r)} A{f(r)},{f(r)} 0 0,1 {pt(x, y + h - r)} "
                f"V{f(y + r)} A{f(r)},{f(r)} 0 0,1 {pt(x + r, y)} Z")
    return (f"M{pt(x + r, y)} A{f(r)},{f(r)} 0 0,0 {pt(x, y + r)} V{f(y + h - r)} A{f(r)},{f(r)} 0 0,0 "
            f"{pt(x + r, y + h)} H{f(x + w - r)} A{f(r)},{f(r)} 0 0,0 {pt(x + w, y + h - r)} V{f(y + r)} "
            f"A{f(r)},{f(r)} 0 0,0 {pt(x + w - r, y)} Z")


def frame(x, y, w, h, r=3, t=W):
    """A rounded rectangle outline whose stroke is centred on the given box."""
    return rrect(x - t / 2, y - t / 2, w + t, h + t, r + t / 2) + " " + rrect(x + t / 2, y + t / 2, w - t, h - t, max(0.5, r - t / 2), hole=True)


def dot(x, y, r=1.25):
    return circle(x, y, r)


def join(*parts):
    return " ".join(parts)


# ------------------------------------------------------------------------------------------ shared pieces
def arrow_head(tip, direction, size=4.5):
    x, y = tip
    dx, dy = direction
    px, py = -dy, dx
    return line((x - dx * size + px * size, y - dy * size + py * size), (x, y),
                (x - dx * size - px * size, y - dy * size - py * size))


def cloud_outline(y=0.0):
    return join(arc(8, 14 + y, 4, 90, 260), arc(13, 10 + y, 5, 195, 330), arc(17.5, 14 + y, 3.5, 265, 450),
                line((8, 18 + y), (17.5, 18 + y)))


def person(cx, cy, scale=1.0):
    return join(ring(cx, cy - 3.5 * scale, 3 * scale), arc(cx, cy + 6.5 * scale, 6 * scale, 200, 340))


def lock_small(x, y):
    return join(arc(x, y - 1.2, 1.9, 180, 360, w=1.6), rrect(x - 3.2, y - 0.6, 6.4, 5, 1.2))


def drive_body(y=13.0):
    return join(frame(3, y, 18, 7, 2), dot(17, y + 3.5, 1.2), line((6.5, y + 3.5), (11, y + 3.5)), line((5, y), (7.5, 5.5), (16.5, 5.5), (19, y)))


def letter_circle(points):
    return join(ring(12, 12, 9), *(line(*stroke, w=1.8) for stroke in points))


def question(y=0.0, scale=1.0):
    return join(arc(12, 8.5 * scale + y + (1 - scale) * 4, 3.4 * scale, 190, 420), line((12, 12 + y), (12, 13.5 * scale + y + (1 - scale) * 6)),
                dot(12, 17.5 + y, 1.3))


ICONS = {
    # actions
    "Plus": line((12, 5), (12, 19)) + " " + line((5, 12), (19, 12)),
    "Close": line((6, 6), (18, 18)) + " " + line((18, 6), (6, 18)),
    "Check": line((5, 12.5), (10, 17.5), (19, 7)),
    "ChevronLeft": line((14.5, 6), (8.5, 12), (14.5, 18)),
    "ChevronRight": line((9.5, 6), (15.5, 12), (9.5, 18)),
    "ArrowLeft": join(line((19, 12), (5.5, 12)), arrow_head((5, 12), (-1, 0), 5.5)),
    "ArrowRight": join(line((5, 12), (18.5, 12)), arrow_head((19, 12), (1, 0), 5.5)),
    "ArrowUpThin": join(line((12, 19.5), (12, 5.5)), arrow_head((12, 5), (0, -1), 4.5)),
    "ArrowDownThin": join(line((12, 4.5), (12, 18.5)), arrow_head((12, 19), (0, 1), 4.5)),
    "MenuDown": polygon([(7, 10), (17, 10), (12, 15.5)]),
    "MenuUp": polygon([(7, 14), (17, 14), (12, 8.5)]),
    "SortVariant": join(line((4, 7), (20, 7)), line((4, 12), (15, 12)), line((4, 17), (10, 17))),
    "DotsHorizontal": join(dot(5.5, 12, 1.7), dot(12, 12, 1.7), dot(18.5, 12, 1.7)),
    "Magnify": join(ring(10.5, 10.5, 6), line((15, 15), (20, 20))),
    "Refresh": join(arc(12, 12, 7, 300, 600), arrow_head((8.9, 5.2), (0.866, -0.5), 3.8)),
    "ContentCopy": join(frame(8.5, 8.5, 11, 12, 2.5), line((5, 15.5), (4.5, 15), (4.5, 5.5), (5.5, 4.5), (14.5, 4.5), (15.5, 5))),
    "OpenInNew": join(line((10, 4.5), (5.5, 4.5), (4.5, 5.5), (4.5, 18.5), (5.5, 19.5), (18.5, 19.5), (19.5, 18.5), (19.5, 14)),
                      line((13, 4.5), (19.5, 4.5), (19.5, 11)), line((19, 5), (11.5, 12.5))),
    "PencilOutline": join(line((14.5, 5.5), (18.5, 9.5)), line((16.5, 3.5), (20.5, 7.5), (8.5, 19.5), (4, 20), (4.5, 15.5), (16.5, 3.5))),
    "PencilOffOutline": join(line((14.5, 5.5), (18.5, 9.5)), line((16.5, 3.5), (20.5, 7.5), (14, 14)), line((10.5, 17.5), (8.5, 19.5), (4, 20), (4.5, 15.5), (6.5, 13.5)), line((3.5, 3.5), (20.5, 20.5))),
    "DeleteOutline": join(line((4, 6.5), (20, 6.5)), line((9.5, 6), (10, 3.5), (14, 3.5), (14.5, 6)),
                          line((6, 7), (7, 19), (8, 20.5), (16, 20.5), (17, 19), (18, 7)), line((10, 10.5), (10, 16.5)), line((14, 10.5), (14, 16.5))),
    "Play": polygon([(8, 5), (19, 12), (8, 19)]),
    "Stop": rrect(6, 6, 12, 12, 2),
    "PlayCircleOutline": join(ring(12, 12, 9), polygon([(10, 8), (16, 12), (10, 16)])),
    "Power": join(arc(12, 13, 7.5, 300, 600), line((12, 3.5), (12, 11))),
    "Login": join(line((13.5, 4.5), (18.5, 4.5), (19.5, 5.5), (19.5, 18.5), (18.5, 19.5), (13.5, 19.5)), line((4, 12), (13.5, 12)), arrow_head((14, 12), (1, 0), 4)),
    "ExitToApp": join(line((10.5, 4.5), (5.5, 4.5), (4.5, 5.5), (4.5, 18.5), (5.5, 19.5), (10.5, 19.5)), line((9.5, 12), (19, 12)), arrow_head((19.5, 12), (1, 0), 4)),
    "DownloadOutline": join(line((12, 4), (12, 14.5)), arrow_head((12, 15), (0, 1), 4.5), line((4.5, 15), (4.5, 19.5), (19.5, 19.5), (19.5, 15))),
    "UploadOutline": join(line((12, 15.5), (12, 5)), arrow_head((12, 4.5), (0, -1), 4.5), line((4.5, 15), (4.5, 19.5), (19.5, 19.5), (19.5, 15))),
    "SwapHorizontal": join(line((19, 8), (5.5, 8)), arrow_head((5, 8), (-1, 0), 3.5), line((5, 16), (18.5, 16)), arrow_head((19, 16), (1, 0), 3.5)),
    "SwapVertical": join(line((8, 19), (8, 5.5)), arrow_head((8, 5), (0, -1), 3.5), line((16, 5), (16, 18.5)), arrow_head((16, 19), (0, 1), 3.5)),
    "CogOutline": join(ring(12, 12, 3), ring(12, 12, 6.8, 1.8),
                       *(capsule((12 + 7.6 * math.cos(math.radians(a)), 12 + 7.6 * math.sin(math.radians(a))),
                                 (12 + 9.4 * math.cos(math.radians(a)), 12 + 9.4 * math.sin(math.radians(a))), 1.6) for a in range(0, 360, 45))),
    # states and information
    "CheckCircleOutline": join(ring(12, 12, 9), line((7.5, 12.5), (10.5, 15.5), (16.5, 9))),
    "CloseCircleOutline": join(ring(12, 12, 9), line((9, 9), (15, 15)), line((15, 9), (9, 15))),
    "AlertOutline": join(line((12, 4), (21, 19.5), (3, 19.5), (12, 4)), line((12, 9.5), (12, 13.5)), dot(12, 16.5, 1.2)),
    "AlertCircleOutline": join(ring(12, 12, 9), line((12, 7), (12, 12.5)), dot(12, 16, 1.25)),
    "InformationOutline": join(ring(12, 12, 9), line((12, 11), (12, 16.5)), dot(12, 7.8, 1.25)),
    "HelpCircleOutline": join(ring(12, 12, 9), arc(12, 9.6, 2.6, 190, 420, w=1.9), line((12, 12.2), (12, 13.3), w=1.9), dot(12, 16.4, 1.2)),
    "Help": join(arc(12, 8.5, 4, 190, 420), line((12, 12.5), (12, 14)), dot(12, 18.5, 1.4)),
    "ClockOutline": join(ring(12, 12, 9), line((12, 7), (12, 12), (15.5, 14))),
    "BellOutline": join(line((6, 17), (6, 11)), arc(12, 11, 6, 180, 360), line((18, 11), (18, 17)), line((4.5, 17), (19.5, 17)), arc(12, 18.5, 2.2, 0, 180, w=1.8)),
    "ChartTimelineVariant": join(line((3.5, 17), (8.5, 11), (12.5, 14.5), (19.5, 6.5)), line((3.5, 20.5), (20.5, 20.5))),
    "ShieldCheckOutline": join(line((12, 3.5), (19.5, 6.5), (19.5, 11.5)), arc(12, 11.5, 7.5, 0, 90), line((12, 3.5), (4.5, 6.5), (4.5, 11.5)), arc(12, 11.5, 7.5, 90, 180), line((8.5, 12), (11, 14.5), (15.5, 9.5))),
    "LockOutline": join(line((8, 10.5), (8, 8)), arc(12, 8, 4, 180, 360), line((16, 8), (16, 10.5)), frame(5, 10.5, 14, 10, 2.5), dot(12, 15.5, 1.4)),
    "KeyVariant": join(ring(8, 12, 4), line((12, 12), (21, 12)), line((17, 12), (17, 15.5)), line((20, 12), (20, 14.5))),
    "AlphaRCircleOutline": letter_circle([((9.5, 17), (9.5, 7.5), (13, 7.5), (14.5, 9), (14.5, 10.5), (13, 12), (9.5, 12)), ((12, 12), (14.8, 16.8))]),
    "AlphaWCircleOutline": letter_circle([((7.5, 7.5), (9.3, 16.5), (12, 10.5), (14.7, 16.5), (16.5, 7.5))]),
    # people and work
    "AccountOutline": join(ring(12, 8, 3.6), arc(12, 20.5, 7, 200, 340), line((5.4, 18.2), (5.5, 20)), line((18.6, 18.2), (18.5, 20))),
    "AccountGroupOutline": join(ring(12, 9, 3), arc(12, 20.5, 5.8, 205, 335), ring(5.5, 10.5, 2), ring(18.5, 10.5, 2), arc(5.5, 19, 3.6, 215, 300), arc(18.5, 19, 3.6, 240, 325)),
    "AccountKeyOutline": join(ring(9, 8, 3.4), arc(9, 20, 6.5, 205, 330), ring(17.5, 13, 2.2, 1.8), line((17.5, 15.2), (17.5, 20.5), w=1.8), line((17.5, 18.5), (19.5, 18.5), w=1.8)),
    "BriefcaseOutline": join(frame(3.5, 8, 17, 12, 2.5), line((9, 7.5), (9, 5.5), (10, 4.5), (14, 4.5), (15, 5.5), (15, 7.5)), line((4, 13), (20, 13))),
    # files and storage
    "FolderOutline": join(line((3.5, 18), (3.5, 6), (4.5, 5), (9, 5), (11, 7), (19.5, 7), (20.5, 8), (20.5, 18), (19.5, 19), (4.5, 19), (3.5, 18))),
    "FolderOpenOutline": join(line((3.5, 18), (3.5, 6), (4.5, 5), (9, 5), (11, 7), (17.5, 7), (18.5, 8), (18.5, 10)), line((3.5, 18), (6.5, 11), (21, 11), (18, 19), (4.5, 19))),
    "FolderNetworkOutline": join(line((3.5, 13.5), (3.5, 4.5), (4.5, 3.5), (8.5, 3.5), (10, 5), (19.5, 5), (20.5, 6), (20.5, 13.5), (19.5, 14.5), (4.5, 14.5), (3.5, 13.5)),
                                 line((12, 15), (12, 18)), line((3.5, 20.5), (9.5, 20.5)), line((14.5, 20.5), (20.5, 20.5)), frame(9.5, 18, 5, 5, 1.2, 1.8)),
    "FileDocumentOutline": join(line((14, 3.5), (6, 3.5), (5, 4.5), (5, 19.5), (6, 20.5), (18, 20.5), (19, 19.5), (19, 8.5), (14, 3.5)), line((14, 4), (14, 8.5), (18.5, 8.5)), line((8.5, 13), (15.5, 13)), line((8.5, 16.5), (13.5, 16.5))),
    "FileLockOutline": join(line((14, 3.5), (6, 3.5), (5, 4.5), (5, 19.5), (6, 20.5), (11, 20.5)), line((14, 3.5), (19, 8.5), (19, 11)), line((14, 4), (14, 8.5), (18.5, 8.5)), lock_small(17, 17)),
    "ArchiveOutline": join(frame(3, 4, 18, 5, 1.5), line((5, 9.5), (5, 19), (6, 20), (18, 20), (19, 19), (19, 9.5)), line((10, 13), (14, 13))),
    "BucketOutline": join(ellipse_ring(12, 7, 7.5, 3), line((4.5, 7.5), (6.5, 19), (7.5, 20), (16.5, 20), (17.5, 19), (19.5, 7.5))),
    "DatabaseOutline": join(ellipse_ring(12, 6.5, 7.5, 3), line((4.5, 6.5), (4.5, 17.5)), line((19.5, 6.5), (19.5, 17.5)),
                            line((4.5, 17.5), (6, 19.5), (9, 20.5), (15, 20.5), (18, 19.5), (19.5, 17.5)),
                            line((4.5, 12), (6, 14), (9, 15), (15, 15), (18, 14), (19.5, 12))),
    "Database": join(ellipse(12, 6.5, 8, 3.5), line((4.5, 9.5), (6, 11.5), (9, 12.5), (15, 12.5), (18, 11.5), (19.5, 9.5)),
                     line((4.5, 15), (6, 17), (9, 18), (15, 18), (18, 17), (19.5, 15)), line((4.5, 6.5), (4.5, 18.5)), line((19.5, 6.5), (19.5, 18.5)),
                     line((4.5, 18.5), (6, 20.5), (9, 21.5), (15, 21.5), (18, 20.5), (19.5, 18.5))),
    "Harddisk": drive_body(),
    "HarddiskPlus": join(frame(3, 13, 18, 7, 2), dot(17, 16.5, 1.2), line((5, 13), (7.5, 8.5), (9, 8.5)), line((19, 13), (18, 11)),
                         line((15, 3), (15, 9)), line((12, 6), (18, 6))),
    "HarddiskRemove": join(frame(3, 13, 18, 7, 2), dot(17, 16.5, 1.2), line((5, 13), (7.5, 8.5), (9, 8.5)), line((19, 13), (18, 11)),
                           line((12.5, 3.5), (17.5, 8.5)), line((17.5, 3.5), (12.5, 8.5))),
    "Server": join(frame(4, 4, 16, 6.5, 2), frame(4, 13.5, 16, 6.5, 2), dot(8, 7.25, 1.2), dot(8, 16.75, 1.2), line((12, 7.25), (16, 7.25)), line((12, 16.75), (16, 16.75))),
    "Nas": join(frame(4, 3.5, 16, 17, 2.5), frame(7.5, 7, 3.5, 8, 1, 1.6), frame(13, 7, 3.5, 8, 1, 1.6), dot(9.25, 17.5, 1.1), dot(14.75, 17.5, 1.1)),
    "ConsoleNetworkOutline": join(frame(3.5, 3.5, 17, 11.5, 2), line((7, 7.5), (9.5, 9.5), (7, 11.5)), line((11.5, 11.5), (15, 11.5)), line((12, 15.5), (12, 18.5)),
                                  line((3.5, 20.5), (9, 20.5)), line((15, 20.5), (20.5, 20.5)), ring(12, 20.5, 1.8, 1.8)),
    "LanConnect": join(frame(3.5, 3.5, 7, 6, 1.5), frame(13.5, 14.5, 7, 6, 1.5), line((7, 10), (7, 13.5), (17, 13.5), (17, 14))),
    "LanDisconnect": join(frame(3.5, 3.5, 7, 6, 1.5), frame(13.5, 14.5, 7, 6, 1.5), line((7, 10), (7, 12.5)), line((17, 14), (17, 11.5)), line((10, 15), (14, 10))),
    "Web": join(ring(12, 12, 9), ellipse_ring(12, 12, 3.8, 9, 1.8), line((3.5, 12), (20.5, 12), w=1.8)),
    # clouds
    "CloudOutline": cloud_outline(),
    "CloudUploadOutline": join(cloud_outline(-1), line((12, 20.5), (12, 12.5)), arrow_head((12, 12), (0, -1), 3)),
    "CloudLockOutline": join(arc(7.5, 13, 3.8, 90, 260), arc(12.5, 9, 4.8, 195, 330), arc(17, 12.5, 3.4, 265, 360), line((7.5, 16.8), (11, 16.8)), lock_small(17, 18)),
}

# Filled variants: a disc or a cylinder with the symbol cut out of it.
ICONS["CheckCircle"] = join(circle(12, 12, 10), line((7.5, 12.5), (10.5, 15.5), (16.5, 9), w=2.2, hole=True))
ICONS["Database"] = join(ellipse(12, 5.5, 8, 3.2), ellipse(12, 12, 8, 3.2), ellipse(12, 18.5, 8, 3.2))


def write_axaml(entries):
    lines = [
        "<!--",
        "  Drivio interface icons for the Avalonia shell: original drawings on a 24 x 24 grid, generated by",
        "  assets/icons/render_ui_icons.py (the WPF client gets the same paths in Themes/Icons.xaml).",
        "  Do not edit the paths by hand; change the script and run it again. Keys are \"Icon.\" + name.",
        "-->",
        '<ResourceDictionary xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">',
    ]
    lines += [f'  <StreamGeometry x:Key="Icon.{name}">F1 {data}</StreamGeometry>' for name, data in entries]
    lines.append("</ResourceDictionary>")
    (ROOT / "ui" / "Icons.axaml").write_text("\n".join(lines) + "\n", encoding="utf-8")


def write_xaml(entries):
    lines = [
        '<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"',
        '                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">',
        "    <!--",
        "        Drivio interface icons: original drawings on a 24 x 24 grid, generated by assets/icons/render_ui_icons.py",
        "        (the Avalonia shell gets the same paths in ui/Icons.axaml). shell:Glyph draws them by name (Icon.<Name>).",
        "        Do not edit the paths by hand; change the script and run it again.",
        "    -->",
    ]
    lines += [f'    <Geometry x:Key="Icon.{name}">F1 {data}</Geometry>' for name, data in entries]
    lines.append("</ResourceDictionary>")
    (ROOT / "engine" / "src" / "Drivio.App" / "Themes" / "Icons.xaml").write_text("\n".join(lines) + "\n", encoding="utf-8")


def write_preview(entries):
    def svg(data, size, colour):
        return (f'<svg width="{size}" height="{size}" viewBox="0 0 24 24"><path fill-rule="nonzero" fill="{colour}" '
                f'd="{data}"/></svg>')

    cells = []
    for name, data in entries:
        cells.append(
            f'<div class="cell"><div>{svg(data, 48, "currentColor")}</div><div class="sizes">'
            + "".join(svg(data, s, "currentColor") for s in (24, 20, 16)) + f'</div><span>{name}</span></div>')
    body = "".join(cells)
    html = f"""<!doctype html><meta charset="utf-8"><title>Drivio interface icons</title>
<style>
body{{margin:0;font:11px "Segoe UI",sans-serif;display:grid;grid-template-columns:1fr 1fr}}
section{{padding:12px;display:flex;flex-wrap:wrap;gap:6px;align-content:flex-start}}
.light{{background:#fff;color:#1b1a1f}} .dark{{background:#1b1b1e;color:#ededf0}}
.cell{{width:112px;height:86px;display:flex;flex-direction:column;align-items:center;gap:2px}}
.sizes{{display:flex;gap:6px;align-items:center}} span{{opacity:.7}}
</style><section class="light">{body}</section><section class="dark">{body}</section>"""
    PREVIEW.parent.mkdir(parents=True, exist_ok=True)
    PREVIEW.write_text(html, encoding="utf-8")


if __name__ == "__main__":
    entries = sorted(ICONS.items())
    write_axaml(entries)
    write_xaml(entries)
    write_preview(entries)
    print(f"{len(entries)} interface icons written")
