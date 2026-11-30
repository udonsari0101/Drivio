"""Render Drivio's own flat storage marks as matched PNG and Windows ICO assets."""

from pathlib import Path

from PIL import Image, ImageColor, ImageDraw


OUTPUT = Path(__file__).resolve().parent / "storage"
SCALE = 6

# Original shapes and service initials. The colors identify storage services at a glance.
ART = {
    "akamai-linode": ("#187a70", "nodes"),
    "alibaba-oss": ("#ce591e", "AL"),
    "amazon-s3": ("#a84435", "bucket"),
    "asustor-webdav": ("#3e982e", "AS"),
    "azure-storage": ("#1472c9", "azure"),
    "backblaze-b2": ("#c63344", "B2"),
    "box": ("#256bc4", "box"),
    "ceph": ("#c64250", "CP"),
    "cloudflare-r2": ("#db742f", "sun-cloud"),
    "cloudian": ("#426ca8", "CI"),
    "digitalocean-spaces": ("#286fda", "orbit"),
    "directcloud": ("#16816d", "DC"),
    "dreamhost": ("#3789a9", "moon"),
    "dropbox": ("#3c66dd", "tiles"),
    "filebase": ("#468d6a", "FB"),
    "filen": ("#4870a3", "file"),
    "ftp": ("#af6c2d", "arrows"),
    "garage": ("#556992", "GR"),
    "google-cloud-storage": ("#2b75c6", "cloud-nodes"),
    "google-drive": ("#257a63", "folds"),
    "google-photos": ("#b96528", "spark"),
    "google-workspace": ("#547ac7", "workspace"),
    "ibm-cloud": ("#346bbb", "IC"),
    "idrive-e2": ("#377ec3", "E2"),
    "ionos": ("#425ea6", "IO"),
    "iptime-webdav": ("#447eab", "IP"),
    "koofr": ("#417858", "KF"),
    "leviia": ("#705092", "LV"),
    "local-folder": ("#7460af", "folder"),
    "mailru-cloud": ("#4257c4", "MR"),
    "mega": ("#c73948", "M"),
    "mega-s4": ("#a34059", "S4"),
    "minio": ("#a93761", "MI"),
    "naver-cloud": ("#21825d", "NC"),
    "naver-mybox": ("#28917a", "NB"),
    "naver-works": ("#2b836b", "NW"),
    "nextcloud": ("#198ac8", "network"),
    "nhn-cloud": ("#5373b5", "NH"),
    "onedrive": ("#3271c7", "cloud"),
    "opendrive": ("#515ea9", "OD"),
    "oracle-cloud": ("#b8493a", "OC"),
    "owncloud-webdav": ("#55749b", "OW"),
    "pcloud": ("#168092", "PC"),
    "premiumize": ("#2e787f", "PM"),
    "qnap-webdav": ("#235c9e", "QN"),
    "s3-compatible": ("#8b673b", "S3"),
    "sas-lsaf": ("#416aa6", "SA"),
    "sftp": ("#418566", "lock"),
    "sharepoint": ("#178573", "SP"),
    "storj": ("#4972b7", "nodes"),
    "sugarsync": ("#528b49", "SS"),
    "synology-c2": ("#4c69b8", "C2"),
    "synology-webdav": ("#5a667f", "bays"),
    "tencent-cos": ("#267eab", "TC"),
    "uloz-to": ("#aa5571", "UT"),
    "wasabi": ("#4b8748", "leaf"),
    "wd-webdav": ("#416f9d", "WD"),
    "webdav": ("#6855a8", "web"),
    "yandex-disk": ("#c17728", "YD"),
}

# A small single-stroke alphabet keeps the monograms independent of machine fonts.
LETTERS = {
    "A": (((0, 6), (2, 0), (4, 6)), ((1, 4), (3, 4))),
    "B": (((0, 6), (0, 0), (3, 0), (4, 1), (4, 2), (3, 3), (0, 3)),
          ((3, 3), (4, 4), (4, 5), (3, 6), (0, 6))),
    "C": (((4, 0), (1, 0), (0, 1), (0, 5), (1, 6), (4, 6)),),
    "D": (((0, 0), (2, 0), (4, 2), (4, 4), (2, 6), (0, 6), (0, 0)),),
    "E": (((4, 0), (0, 0), (0, 6), (4, 6)), ((0, 3), (3, 3))),
    "F": (((4, 0), (0, 0), (0, 6)), ((0, 3), (3, 3))),
    "G": (((4, 0), (1, 0), (0, 1), (0, 5), (1, 6), (4, 6), (4, 3), (2, 3)),),
    "H": (((0, 0), (0, 6)), ((4, 0), (4, 6)), ((0, 3), (4, 3))),
    "I": (((0, 0), (4, 0)), ((2, 0), (2, 6)), ((0, 6), (4, 6))),
    "K": (((0, 0), (0, 6)), ((4, 0), (0, 3), (4, 6))),
    "L": (((0, 0), (0, 6), (4, 6)),),
    "M": (((0, 6), (0, 0), (2, 3), (4, 0), (4, 6)),),
    "N": (((0, 6), (0, 0), (4, 6), (4, 0)),),
    "O": (((1, 0), (3, 0), (4, 1), (4, 5), (3, 6), (1, 6), (0, 5), (0, 1), (1, 0)),),
    "P": (((0, 6), (0, 0), (3, 0), (4, 1), (4, 2), (3, 3), (0, 3)),),
    "Q": (((1, 0), (3, 0), (4, 1), (4, 5), (3, 6), (1, 6), (0, 5), (0, 1), (1, 0)),
          ((2, 4), (4, 6))),
    "R": (((0, 6), (0, 0), (3, 0), (4, 1), (4, 2), (3, 3), (0, 3)), ((2, 3), (4, 6))),
    "S": (((4, 0), (1, 0), (0, 1), (0, 2), (1, 3), (3, 3), (4, 4), (4, 5), (3, 6), (0, 6)),),
    "T": (((0, 0), (4, 0)), ((2, 0), (2, 6))),
    "U": (((0, 0), (0, 5), (1, 6), (3, 6), (4, 5), (4, 0)),),
    "V": (((0, 0), (2, 6), (4, 0)),),
    "W": (((0, 0), (1, 6), (2, 3), (3, 6), (4, 0)),),
    "Y": (((0, 0), (2, 3), (4, 0)), ((2, 3), (2, 6))),
    "2": (((0, 1), (1, 0), (3, 0), (4, 1), (4, 2), (0, 6), (4, 6)),),
    "3": (((0, 0), (3, 0), (4, 1), (4, 2), (3, 3), (1, 3)),
          ((3, 3), (4, 4), (4, 5), (3, 6), (0, 6))),
    "4": (((3, 6), (3, 0), (0, 4), (4, 4)),),
}


def blend(start, end, ratio):
    return tuple(round(a + (b - a) * ratio) for a, b in zip(start, end))


def luminance(rgb):
    def channel(value):
        value /= 255
        return value / 12.92 if value <= 0.04045 else ((value + 0.055) / 1.055) ** 2.4

    return sum(weight * channel(value) for weight, value in zip((0.2126, 0.7152, 0.0722), rgb))


def contrast(color, background):
    brighter, darker = sorted((luminance(color), luminance(background)), reverse=True)
    return (brighter + 0.05) / (darker + 0.05)


def palette(color, dark):
    seed = ImageColor.getrgb(color)
    neutral = ImageColor.getrgb("#242036" if dark else "#ffffff")
    target = ImageColor.getrgb("#fcf9ff" if dark else "#1f1831")
    base = blend(neutral, seed, 0.21 if dark else 0.10)
    ink = next(blend(seed, target, step / 32) for step in range(33)
               if contrast(blend(seed, target, step / 32), base) >= 4.5)
    return base, ink, blend(base, ink, 0.68)


class Tile:
    def __init__(self, canvas, base, ink, accent):
        self.canvas = canvas
        self.base = base
        self.ink = ink
        self.accent = accent

    @staticmethod
    def scaled(values):
        return tuple(round(value * SCALE) for value in values)

    def rect(self, box, color=None, radius=3):
        self.canvas.rounded_rectangle(self.scaled(box), radius=radius * SCALE, fill=color or self.ink)

    def dot(self, x, y, radius, color=None):
        self.canvas.ellipse(self.scaled((x - radius, y - radius, x + radius, y + radius)), fill=color or self.ink)

    def line(self, points, width=4.4, color=None):
        points = tuple(points)
        ink = color or self.ink
        self.canvas.line([self.scaled(point) for point in points], fill=ink,
                         width=round(width * SCALE), joint="curve")
        for x, y in points:
            self.dot(x, y, width / 2, ink)

    def poly(self, points, color=None):
        self.canvas.polygon([self.scaled(point) for point in points], fill=color or self.ink)

    def cloud(self, color=None):
        ink = color or self.ink
        self.rect((16, 30, 49, 44), ink, radius=7)
        self.dot(29, 30, 10, ink)
        self.dot(41, 32, 7, ink)

    def monogram(self, mark):
        unit = 3.9 if len(mark) == 1 else 2.55
        width = unit * (4 if len(mark) == 1 else 10)
        x0 = (64 - width) / 2
        y0 = (64 - 6 * unit) / 2
        for index, character in enumerate(mark):
            for segment in LETTERS[character]:
                self.line(((x0 + (index * 6 + x) * unit, y0 + y * unit) for x, y in segment),
                          width=4.1)

    def draw(self, mark):
        match mark:
            case "folds":
                self.poly(((30, 15), (39, 20), (23, 43), (14, 39)))
                self.poly(((38, 20), (51, 38), (40, 38), (33, 29)), self.accent)
                self.poly(((22, 42), (47, 42), (46, 49), (18, 49)), self.ink)
            case "tiles":
                self.poly(((32, 15), (37, 23), (32, 30), (27, 23)))
                self.poly(((24, 26), (29, 33), (24, 40), (16, 33)), self.accent)
                self.poly(((40, 26), (48, 33), (40, 40), (35, 33)))
                self.poly(((32, 36), (39, 43), (32, 50), (25, 43)), self.accent)
            case "azure":
                self.poly(((29, 15), (38, 15), (28, 42), (18, 42)))
                self.poly(((38, 18), (48, 45), (31, 45), (25, 39), (36, 39)), self.accent)
            case "cloud":
                self.cloud()
                self.line(((25, 40), (39, 40)), 3, self.base)
            case "cloud-nodes":
                self.cloud()
                self.line(((24, 36), (32, 28), (40, 36)), 2.7, self.base)
                for x, y in ((24, 36), (32, 28), (40, 36)):
                    self.dot(x, y, 2.5, self.base)
            case "sun-cloud":
                self.dot(42, 24, 8, self.accent)
                self.cloud()
                self.line(((21, 39), (41, 39)), 2.8, self.base)
            case "workspace":
                for x, y in ((17, 17), (34, 17), (17, 34), (34, 34)):
                    self.rect((x, y, x + 13, y + 13), self.accent if x == y else self.ink)
            case "bucket":
                self.poly(((18, 25), (46, 25), (42, 46), (22, 46)))
                self.canvas.ellipse(self.scaled((18, 18, 46, 32)), fill=self.ink)
                self.canvas.ellipse(self.scaled((23, 22, 41, 28)), fill=self.base)
                self.line(((24, 37), (40, 37)), 2.8, self.base)
            case "box":
                self.poly(((32, 15), (47, 24), (47, 40), (32, 49), (17, 40), (17, 24)))
                self.line(((19, 26), (32, 34), (45, 26)), 2.8, self.base)
                self.line(((32, 34), (32, 46)), 2.8, self.base)
            case "web":
                self.dot(32, 32, 16)
                for box in ((25, 19, 39, 45), (19, 26, 45, 38)):
                    self.canvas.ellipse(self.scaled(box), outline=self.base, width=round(2.7 * SCALE))
            case "network":
                self.line(((19, 35), (32, 24), (45, 35)), 4)
                for x, y in ((19, 35), (32, 24), (45, 35)):
                    self.dot(x, y, 6.5)
                    self.dot(x, y, 2.7, self.base)
            case "nodes":
                self.line(((22, 42), (22, 26), (32, 19), (42, 26), (42, 42), (22, 42), (32, 32), (42, 42)), 3.5)
                for x, y in ((22, 42), (22, 26), (32, 19), (42, 26), (42, 42), (32, 32)):
                    self.dot(x, y, 3.6)
            case "lock":
                self.line(((24, 31), (24, 25), (27, 20), (37, 20), (40, 25), (40, 31)), 4.4)
                self.rect((18, 29, 46, 47), radius=5)
                self.line(((30, 38), (32, 40), (36, 36)), 3.2, self.base)
            case "arrows":
                self.line(((17, 25), (46, 25), (39, 18)), 4.2)
                self.line(((47, 39), (18, 39), (25, 46)), 4.2, self.accent)
            case "bays":
                for y in (19, 34):
                    self.rect((17, y, 47, y + 11))
                    self.dot(23, y + 5.5, 2, self.base)
                    self.line(((30, y + 5.5), (41, y + 5.5)), 2.2, self.base)
            case "folder":
                self.rect((16, 25, 48, 45), radius=4)
                self.rect((16, 20, 32, 31), radius=4)
                self.line(((23, 36), (40, 36)), 3, self.base)
            case "file":
                self.poly(((21, 16), (35, 16), (44, 25), (44, 49), (21, 49)))
                self.line(((28, 36), (38, 36)), 2.7, self.base)
                self.line(((28, 42), (37, 42)), 2.7, self.base)
            case "orbit":
                self.dot(32, 31, 15)
                self.dot(32, 31, 9, self.base)
                self.rect((15, 32, 31, 47), self.base)
                self.rect((24, 40, 30, 46), radius=1)
                self.rect((17, 34, 22, 39), self.accent, radius=1)
            case "moon":
                self.dot(33, 32, 15)
                self.dot(27, 26, 13, self.base)
                self.dot(23, 23, 3, self.accent)
            case "leaf":
                self.poly(((18, 39), (20, 28), (45, 19), (45, 35), (32, 46), (22, 46)))
                self.line(((23, 43), (39, 29)), 3, self.base)
            case "spark":
                self.poly(((32, 15), (37, 27), (49, 32), (37, 37), (32, 49), (27, 37), (15, 32), (27, 27)))
            case _:
                self.monogram(mark)


def render(name, color, mark, mode):
    base, ink, accent = palette(color, mode == "dark")
    canvas = Image.new("RGBA", (64 * SCALE, 64 * SCALE))
    tile = Tile(ImageDraw.Draw(canvas), base, ink, accent)
    tile.rect((5, 5, 59, 59), base, radius=13)
    tile.draw(mark)
    destination = OUTPUT / mode
    destination.mkdir(parents=True, exist_ok=True)
    canvas.resize((128, 128), Image.Resampling.LANCZOS).save(destination / f"{name}.png", optimize=True)
    windows = canvas.resize((256, 256), Image.Resampling.LANCZOS)
    windows.save(destination / f"{name}.ico", sizes=[(size, size) for size in (16, 20, 24, 32, 48, 64, 128, 256)])


if __name__ == "__main__":
    for storage, (color, mark) in ART.items():
        for theme in ("light", "dark"):
            render(storage, color, mark, theme)
