"""Render Drivio's storage marks: the Drivio tile with each service's own symbol.

Every mark sits on the Drivio product tile (deep violet with a violet rim) and is drawn in lilac, with gold for one
part where the service's logo is made of several parts, so the marks read as one family next to the Drivio icon.
The symbol is the service's logo in simplified form. Letters are used only where the service's logo is itself a
wordmark (set in Segoe UI Black); where the logo could not be confirmed, the mark is a neutral sign for the kind of
storage (cloud, bucket, NAS). Each theme uses the same silhouette with its own light or dark palette.

Small sizes (16-24 px) have their own drawing: the symbol is enlarged and its strokes are heavier.

Outputs (storage/light and storage/dark):
  <key>.png (128 px, detailed), <key>.small.png (32 px, small drawing), <key>.ico (16-24 small, 32-256 detailed)
Run:  python render_storage.py   (needs Pillow and the Windows Segoe UI Black font)
"""

import math
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

HERE = Path(__file__).resolve().parent
OUTPUT = HERE / "storage"
FONT = Path("C:/Windows/Fonts/seguibl.ttf")
SUPER = 8
TILE = "#2a2146"     # the product tile
RIM = "#4a3d78"      # its rim, which keeps it visible on dark surfaces
LILAC = "#c3b2ff"    # the mark
DIM = "#8f7fd0"      # a second lilac for depth (back shapes)
GOLD = "#ffc865"     # the product mark's accent


LIGHT_PALETTE = {TILE: "#f5f1ff", RIM: "#a796d1", LILAC: "#52388c", DIM: "#715b9d", GOLD: "#93570b"}


class Canvas:
    """A 64-unit square drawn at SUPER x the pixel size. Mark coordinates are zoomed for the small drawing."""

    def __init__(self, pixels, small, dark):
        self.palette = {} if dark else LIGHT_PALETTE
        self.size = pixels * SUPER
        self.unit = self.size / 64
        self.small = small
        self.zoom = 1.14 if small else 1.0
        self.weight = 1.3 if small else 1.0
        self.image = Image.new("RGBA", (self.size, self.size))
        self.draw = ImageDraw.Draw(self.image)

    def p(self, x, y):
        return ((32 + (x - 32) * self.zoom) * self.unit, (32 + (y - 32) * self.zoom) * self.unit)

    def r(self, value):
        return value * self.zoom * self.unit

    def w(self, value):
        return max(1, round(value * self.weight * self.zoom * self.unit))

    def box(self, x0, y0, x1, y1):
        return (*self.p(x0, y0), *self.p(x1, y1))

    def ink(self, colour):
        return self.palette.get(colour, colour)

    def tile(self):
        u = self.unit
        box = (1 * u, 1 * u, 63 * u, 63 * u) if self.small else (3 * u, 3 * u, 61 * u, 61 * u)
        self.draw.rounded_rectangle(box, radius=(13 if self.small else 14) * u, fill=self.ink(TILE), outline=self.ink(RIM),
                                    width=round((3.4 if self.small else 2.2) * u))

    def disc(self, cx, cy, radius, colour=LILAC):
        x, y = self.p(cx, cy)
        r = self.r(radius)
        self.draw.ellipse((x - r, y - r, x + r, y + r), fill=self.ink(colour))

    def oval(self, x0, y0, x1, y1, colour=LILAC, outline=None, width=0):
        self.draw.ellipse(self.box(x0, y0, x1, y1), fill=None if outline else self.ink(colour), outline=self.ink(outline),
                          width=self.w(width) if outline else 0)

    def ring(self, cx, cy, radius, width, colour=LILAC):
        x, y = self.p(cx, cy)
        r = self.r(radius)
        self.draw.ellipse((x - r, y - r, x + r, y + r), outline=self.ink(colour), width=self.w(width))

    def arc(self, cx, cy, radius, start, end, width, colour=LILAC):
        """A stroke along a circular arc whose centre line has the given radius, with round ends."""
        self.line(arc_points(cx, cy, radius, start, end), width, colour)

    def outline(self, points, width, colour=LILAC):
        """A closed stroke of even width."""
        scaled = [self.p(*point) for point in points]
        self.draw.line(scaled + scaled[:2], fill=self.ink(colour), width=self.w(width), joint="curve")

    def line(self, points, width, colour=LILAC):
        scaled = [self.p(*point) for point in points]
        stroke = self.w(width)
        self.draw.line(scaled, fill=self.ink(colour), width=stroke, joint="curve")
        for x, y in scaled:
            self.draw.ellipse((x - stroke / 2, y - stroke / 2, x + stroke / 2, y + stroke / 2), fill=self.ink(colour))

    def poly(self, points, colour=LILAC):
        self.draw.polygon([self.p(*point) for point in points], fill=self.ink(colour))

    def rrect(self, x0, y0, x1, y1, radius, colour=LILAC, outline=None, width=0):
        self.draw.rounded_rectangle(self.box(x0, y0, x1, y1), radius=self.r(radius),
                                    fill=None if outline else self.ink(colour), outline=self.ink(outline),
                                    width=self.w(width) if outline else 0)

    def pie(self, cx, cy, radius, start, end, colour=LILAC):
        x, y = self.p(cx, cy)
        r = self.r(radius)
        self.draw.pieslice((x - r, y - r, x + r, y + r), start, end, fill=self.ink(colour))

    def text(self, letters, cx, cy, width, height, colour=LILAC):
        probe = ImageFont.truetype(str(FONT), 200)
        left, top, right, bottom = probe.getbbox(letters)
        scale = min(self.r(width) / (right - left), self.r(height) / (bottom - top))
        font = ImageFont.truetype(str(FONT), max(4, int(200 * scale)))
        left, top, right, bottom = font.getbbox(letters)
        x, y = self.p(cx, cy)
        self.draw.text((x - (left + right) / 2, y - (top + bottom) / 2), letters, font=font, fill=self.ink(colour))

    def finish(self, pixels):
        return self.image.resize((pixels, pixels), Image.Resampling.LANCZOS)


# ------------------------------------------------------------------------------------------------ geometry
def arc_points(cx, cy, radius, start, end, step=2.0):
    """Points of a circular arc in mark units; angles in degrees, clockwise on screen, from start to end."""
    count = max(2, int(abs(end - start) / step) + 1)
    return [(cx + radius * math.cos(math.radians(start + (end - start) * i / (count - 1))),
             cy + radius * math.sin(math.radians(start + (end - start) * i / (count - 1)))) for i in range(count)]


def angle_of(cx, cy, x, y):
    return math.degrees(math.atan2(y - cy, x - cx)) % 360


def upper_intersection(a, b):
    """The upper (smaller y) crossing point of two circles (cx, cy, r)."""
    (x0, y0, r0), (x1, y1, r1) = a, b
    d = math.hypot(x1 - x0, y1 - y0)
    along = (r0 * r0 - r1 * r1 + d * d) / (2 * d)
    h = math.sqrt(max(0.0, r0 * r0 - along * along))
    mx, my = x0 + along * (x1 - x0) / d, y0 + along * (y1 - y0) / d
    p1 = (mx + h * (y1 - y0) / d, my - h * (x1 - x0) / d)
    p2 = (mx - h * (y1 - y0) / d, my + h * (x1 - x0) / d)
    return p1 if p1[1] < p2[1] else p2


def increasing(start, end):
    return end if end > start else end + 360


CLOUD = ((19, 38, 7), (31, 29.5, 11.5), (45, 38.5, 6.5))   # left, top, right circles; the bottom is y = 45


def cloud_outline_points(offset=0.0):
    """One closed outline: the left circle from the bottom up, the top circle, the right circle down to the bottom.
    A positive offset grows the outline evenly (every circle and the flat bottom move out by the same amount)."""
    left, top, right = ((x, y, r + offset) for x, y, r in CLOUD)
    a = upper_intersection(left, top)
    b = upper_intersection(top, right)
    points = arc_points(left[0], left[1], left[2], 90, increasing(90, angle_of(left[0], left[1], *a)))
    start = angle_of(top[0], top[1], *a)
    points += arc_points(top[0], top[1], top[2], start, increasing(start, angle_of(top[0], top[1], *b)))[1:]
    start = angle_of(right[0], right[1], *b)
    points += arc_points(right[0], right[1], right[2], start, increasing(start, 90))[1:]
    return points


def tangent_angles(px, py, cx, cy, r):
    d = math.hypot(px - cx, py - cy)
    phi = math.atan2(py - cy, px - cx)
    alpha = math.acos(r / d)
    return math.degrees(phi + alpha), math.degrees(phi - alpha)


def teardrop(tip, centre, radius):
    """A drop: a circle with straight sides that leave it at a tangent and meet at the tip."""
    (px, py), (cx, cy) = tip, centre
    first, second = tangent_angles(px, py, cx, cy, radius)
    return [tip] + arc_points(cx, cy, radius, first, increasing(first, second))


# ------------------------------------------------------------------------------------------------ shared signs
def cloud(c, colour=LILAC, dx=0.0, dy=0.0, scale=1.0):
    c.poly([(32 + (x - 32) * scale + dx, 32 + (y - 32) * scale + dy) for x, y in cloud_outline_points()], colour)


def cloud_outline(c, width=5.0, scale=0.94):
    """A cloud drawn as a band of even width: the outline grown by half the width, less the outline shrunk by it."""
    half = width * c.weight / 2

    def placed(points):
        return [(32 + (x - 32) * scale, 32 + (y - 32) * scale + 1) for x, y in points]

    c.poly(placed(cloud_outline_points(half)))
    c.poly(placed(cloud_outline_points(-half)), TILE)

def bucket(c, top=15, bottom=49):
    c.poly(((15, top + 5), (49, top + 5), (44, bottom - 3), (20, bottom - 3)))
    c.oval(20, bottom - 6, 44, bottom)
    c.oval(15, top, 49, top + 10)
    c.oval(18.5, top + 2.6, 45.5, top + 7.4, TILE)


def nas(c):
    c.rrect(16, 11, 48, 53, 5)
    c.rrect(21, 17, 43, 24, 2, TILE)
    c.rrect(21, 28, 43, 35, 2, TILE)
    c.disc(24, 45, 2.4, GOLD)


def diamond(c, cx, cy, hw, hh, colour=LILAC):
    c.poly(((cx, cy - hh), (cx + hw, cy), (cx, cy + hh), (cx - hw, cy)), colour)


def arrow(c, tail, head, width, colour=LILAC):
    c.line((tail, head), width, colour)
    (x0, y0), (x1, y1) = tail, head
    length = math.hypot(x1 - x0, y1 - y0)
    ux, uy = (x1 - x0) / length, (y1 - y0) / length
    size = 6.5 * c.weight
    c.poly(((x1 + ux * 2, y1 + uy * 2), (x1 - ux * size - uy * size * 0.8, y1 - uy * size + ux * size * 0.8),
            (x1 - ux * size + uy * size * 0.8, y1 - uy * size - ux * size * 0.8)), colour)


# ------------------------------------------------------------------------------------------- service symbols
def akamai(c):            # a crescent sweep with two inner waves
    c.disc(30, 33, 19)
    c.disc(37, 29, 15.5, TILE)
    c.arc(41, 36, 8.6, 195, 300, 3.4, GOLD)
    c.arc(41, 36, 3.4, 200, 300, 3.0, GOLD)


def alibaba(c):           # [-]
    c.line(((25, 19), (15, 19), (15, 45), (25, 45)), 5.6)
    c.line(((39, 19), (49, 19), (49, 45), (39, 45)), 5.6)
    c.line(((26.5, 32), (37.5, 32)), 5.6, GOLD)


def amazon_s3(c):         # the S3 bucket over the Amazon smile
    bucket(c, 9, 37)
    c.arc(32, 21, 22, 128, 56, 3.6, GOLD)
    end = math.radians(56)
    x, y = 32 + 22 * math.cos(end), 21 + 22 * math.sin(end)
    ux, uy = math.sin(end), -math.cos(end)              # the direction of travel at the right end
    size = 3.6 * c.weight
    c.poly(((x + ux * size * 1.3, y + uy * size * 1.3),
            (x - ux * size * 0.6 + uy * size, y - uy * size * 0.6 - ux * size),
            (x - ux * size * 0.6 - uy * size, y - uy * size * 0.6 + ux * size)), GOLD)


def azure(c):             # the two-part A, an even gap between the parts
    c.poly(((13, 48), (28, 15), (37, 15), (24, 48)))
    c.poly(((34.5, 29), (51, 48), (27, 48)), GOLD)


def backblaze(c):         # the flame
    c.poly(teardrop((34, 11), (32, 38), 12))
    c.poly(teardrop((33.5, 27), (32, 41), 5.5), GOLD)


def box(c):               # wordmark
    c.text("box", 32, 32.5, 42, 24)


def ceph(c):              # the cephalopod
    c.disc(32, 24, 10.5)
    c.line(((25, 30), (21, 40), (14, 46)), 4.6)
    c.line(((32, 33), (32, 49)), 4.6)
    c.line(((39, 30), (43, 40), (50, 46)), 4.6)


def cloudflare(c):        # the large cloud in front of a small one
    for x, y, r in ((41, 29, 8.5), (48, 34, 5.5)):
        c.disc(x, y, r, GOLD)
    c.rrect(36, 31, 54, 39.5, 4, GOLD)
    for x, y, r in ((19, 37, 7.5), (31, 29, 12)):
        c.disc(x, y, r)
    c.rrect(11.5, 35, 47, 44.5, 4.5)


def digitalocean(c):      # the open ring that ends in pixel squares
    w = 6.6 * c.weight
    cx, cy, r = 34, 28, 13
    c.poly(arc_points(cx, cy, r + w / 2, 180, 450) + arc_points(cx, cy, r - w / 2, 450, 180))
    end = cy + r                                        # the ring ends flat at the bottom, on x = cx
    c.poly(((cx - w, end - w / 2), (cx + 0.2, end - w / 2), (cx + 0.2, end + w / 2), (cx - w, end + w / 2)))
    s2, s3 = 0.7 * w, 0.5 * w
    x2, y2 = cx - w - s2, end + w / 2
    c.poly(((x2, y2), (x2 + s2, y2), (x2 + s2, y2 + s2), (x2, y2 + s2)))
    x3, y3 = x2 - s3, y2 - s3
    c.poly(((x3, y3), (x3 + s3, y3), (x3 + s3, y3 + s3), (x3, y3 + s3)))


def dreamhost(c):         # the moon in a circle
    c.ring(32, 32, 19, 4.2)
    c.disc(30, 33.5, 11.5, GOLD)
    c.disc(35.5, 28.5, 10, TILE)


def dropbox(c):           # the open box of diamonds
    for x, y in ((22, 21), (42, 21), (22, 35), (42, 35)):
        diamond(c, x, y, 10, 7)
    diamond(c, 32, 45.5, 8.5, 6)


def ftp(c):
    arrow(c, (16, 25), (46, 25), 4.6)
    arrow(c, (48, 40), (18, 40), 4.6, GOLD)


def google_cloud(c):      # the cloud outline
    cloud_outline(c, 5.2)


def google_drive(c):      # the triangle of three bands
    c.poly(((32, 12), (9, 49), (55, 49)))
    c.poly(((32, 28), (23.5, 42), (40.5, 42)), TILE)
    side = 23 * (41.5 - 12) / 37                       # where the band's top meets the triangle's sides
    c.poly(((9, 49), (55, 49), (32 + side, 41.5), (32 - side, 41.5)), GOLD)


def google_photos(c):     # the pinwheel
    c.pie(32, 23, 9, 90, 270)
    c.pie(41, 32, 9, 180, 360)
    c.pie(32, 41, 9, 270, 450, GOLD)
    c.pie(23, 32, 9, 0, 180)


def google_workspace(c):  # four tiles
    for i, (x, y) in enumerate(((15, 15), (34, 15), (15, 34), (34, 34))):
        c.rrect(x, y, x + 15, y + 15, 4, GOLD if i == 3 else LILAC)


def ibm(c):               # the striped wordmark
    c.text("IBM", 32, 32, 46, 21)
    if not c.small:
        for k in range(1, 8):
            y = 21.5 + k * 21 / 8
            c.rrect(6, y - 0.55, 58, y + 0.55, 0, TILE)


def letters(word, width=42, height=26, small=None):
    def draw(c):
        c.text(small if c.small and small else word, 32, 32.5, width, height)
    return draw


def local_folder(c):
    c.rrect(11, 16, 29, 26, 3)
    c.rrect(11, 20, 53, 48, 4)
    c.rrect(11, 26, 53, 48, 4, DIM)


def mail_ru(c):
    c.text("@", 32, 33, 40, 40)


def mega(c):              # M in a circle
    c.disc(32, 32, 19)
    c.text("M", 32, 32.5, 21, 17, TILE)


def mega_s4(c):           # MEGA's circle as a ring, for its object storage
    c.ring(32, 32, 19, 4.4)
    c.text("M", 32, 32.5, 19, 15.5)


def naver_works(c):       # the speech bubble with W
    c.rrect(11, 13, 53, 44, 9)
    c.poly(((18, 40), (16, 53), (31, 43)))
    c.text("W", 32, 28.5, 27, 19, TILE)


def nextcloud(c):         # three rings
    c.ring(32, 32, 9.5, 4.6)
    c.ring(14.5, 32, 5.6, 3.8)
    c.ring(49.5, 32, 5.6, 3.8)


def mybox(c):             # an open box (logo not confirmed)
    c.poly(((14, 24), (32, 32), (32, 52), (14, 44)))
    c.poly(((50, 24), (32, 32), (32, 52), (50, 44)), DIM)
    c.poly(((14, 24), (32, 15), (50, 24), (32, 32)), GOLD)


def onedrive(c):          # a cloud in front of a second one
    cloud(c, DIM, dx=-6, dy=-8, scale=0.72)
    cloud(c, dy=2)


def oracle(c):            # the capsule ring
    c.rrect(9, 21, 55, 43, 11, outline=LILAC, width=6.2)


def owncloud(c):          # a cloud of circles
    cloud_outline(c, 4.4)
    c.disc(25, 38.5, 3.8)
    c.disc(33.5, 34, 5.2)
    c.disc(41, 39.5, 3, GOLD)


def pcloud(c):            # the cloud with its p
    cloud(c)
    c.text("p", 33, 37, 11, 15, TILE)


def sftp(c):              # a terminal prompt
    c.rrect(11, 14, 53, 50, 6, outline=LILAC, width=4.2)
    c.line(((20, 26), (26.5, 32), (20, 38)), 4.2, GOLD)
    c.line(((31, 38.5), (42, 38.5)), 4.2)


def sharepoint(c):        # circles with the S tile
    c.disc(37, 23, 12.5)
    c.disc(44, 37, 8.5, DIM)
    c.disc(37, 47, 6)
    c.rrect(9, 21, 32, 44, 4, GOLD)
    c.text("S", 20.5, 32.5, 13, 16, TILE)


def storj(c):             # the node ring
    points = [(32 + 16 * math.cos(math.radians(a)), 32 + 16 * math.sin(math.radians(a))) for a in range(-90, 270, 60)]
    c.line(points + [points[0]], 3.2)
    c.line((points[0], (32, 32), points[2]), 3.2)
    c.line(((32, 32), points[4]), 3.2)
    for x, y in points:
        c.disc(x, y, 4.4)
    c.disc(32, 32, 4.6, GOLD)


def tencent(c):           # the cloud with its inner sweep
    cloud_outline(c, 4.8)
    c.arc(32, 45, 9, 215, 325, 3.6, GOLD)


def webdav(c):            # a globe (the protocol has no logo)
    c.ring(32, 32, 18.5, 4.6 if not c.small else 4.2)
    c.line(((14.5, 32), (49.5, 32)), 3.4)
    c.oval(25.5, 14, 38.5, 50, outline=LILAC, width=3.4)


GENERIC_CLOUD = cloud
GENERIC_BUCKET = bucket

# The key, the symbol, and where the symbol comes from ("logo", "wordmark" or "kind" when the service's own logo
# could not be confirmed and a neutral sign of its kind is shown).
MARKS = {
    "akamai-linode": (akamai, "logo"),
    "alibaba-oss": (alibaba, "logo"),
    "amazon-s3": (amazon_s3, "logo"),
    "asustor-webdav": (nas, "kind"),
    "azure-storage": (azure, "logo"),
    "backblaze-b2": (backblaze, "logo"),
    "box": (box, "wordmark"),
    "ceph": (ceph, "logo"),
    "cloudflare-r2": (cloudflare, "logo"),
    "cloudian": (GENERIC_BUCKET, "kind"),
    "digitalocean-spaces": (digitalocean, "logo"),
    "directcloud": (GENERIC_CLOUD, "kind"),
    "dreamhost": (dreamhost, "logo"),
    "dropbox": (dropbox, "logo"),
    "filebase": (GENERIC_BUCKET, "kind"),
    "filen": (GENERIC_CLOUD, "kind"),
    "ftp": (ftp, "kind"),
    "garage": (GENERIC_BUCKET, "kind"),
    "google-cloud-storage": (google_cloud, "logo"),
    "google-drive": (google_drive, "logo"),
    "google-photos": (google_photos, "logo"),
    "google-workspace": (google_workspace, "logo"),
    "ibm-cloud": (ibm, "wordmark"),
    "idrive-e2": (letters("e2", 36, 26), "wordmark"),
    "ionos": (letters("IONOS", 48, 15), "wordmark"),
    "iptime-webdav": (letters("ip", 30, 30), "wordmark"),
    "koofr": (GENERIC_CLOUD, "kind"),
    "leviia": (GENERIC_BUCKET, "kind"),
    "local-folder": (local_folder, "kind"),
    "mailru-cloud": (mail_ru, "logo"),
    "mega-s4": (mega_s4, "logo"),
    "mega": (mega, "logo"),
    "minio": (GENERIC_BUCKET, "kind"),
    "naver-cloud": (letters("N", 26, 26), "wordmark"),
    "naver-mybox": (mybox, "kind"),
    "naver-works": (naver_works, "logo"),
    "nextcloud": (nextcloud, "logo"),
    "nhn-cloud": (letters("NHN", 44, 20), "wordmark"),
    "onedrive": (onedrive, "logo"),
    "opendrive": (GENERIC_CLOUD, "kind"),
    "oracle-cloud": (oracle, "logo"),
    "owncloud-webdav": (owncloud, "logo"),
    "pcloud": (pcloud, "logo"),
    "premiumize": (GENERIC_CLOUD, "kind"),
    "qnap-webdav": (letters("QNAP", 44, 17, small="Q"), "wordmark"),
    "s3-compatible": (GENERIC_BUCKET, "kind"),
    "sas-lsaf": (letters("S", 26, 30), "wordmark"),
    "sftp": (sftp, "kind"),
    "sharepoint": (sharepoint, "logo"),
    "storj": (storj, "logo"),
    "sugarsync": (GENERIC_CLOUD, "kind"),
    "synology-c2": (letters("C2", 36, 24), "wordmark"),
    "synology-webdav": (letters("S", 26, 30), "wordmark"),
    "tencent-cos": (tencent, "logo"),
    "uloz-to": (GENERIC_CLOUD, "kind"),
    "wasabi": (GENERIC_BUCKET, "kind"),
    "wd-webdav": (letters("WD", 40, 24), "wordmark"),
    "webdav": (webdav, "kind"),
    "yandex-disk": (letters("Я", 24, 30), "wordmark"),
}


def render(key, pixels, small, dark):
    c = Canvas(pixels, small, dark)
    c.tile()
    MARKS[key][0](c)
    return c.finish(pixels)


SMALL_SIZES = (16, 20, 24)
ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)


def write(key):
    for theme in ("light", "dark"):
        dark = theme == "dark"
        large = render(key, 128, False, dark)
        small = render(key, 32, True, dark)
        frames = [render(key, size, size in SMALL_SIZES, dark) for size in ICO_SIZES]
        folder = OUTPUT / theme
        folder.mkdir(parents=True, exist_ok=True)
        large.save(folder / f"{key}.png", optimize=True)
        small.save(folder / f"{key}.small.png", optimize=True)
        frames[-1].save(folder / f"{key}.ico", sizes=[f.size for f in frames], append_images=frames[:-1])


if __name__ == "__main__":
    shipped = {p.stem for p in (OUTPUT / "light").glob("*.ico")}
    missing = shipped - set(MARKS)
    if missing:
        raise SystemExit(f"no mark for: {sorted(missing)}")
    for key in MARKS:
        write(key)
    kinds = {}
    for key, (_, source) in MARKS.items():
        kinds.setdefault(source, []).append(key)
    print(f"{len(MARKS)} storage marks written to {OUTPUT}")
    print("neutral signs (logo not confirmed):", ", ".join(k for k in kinds.get("kind", [])))
