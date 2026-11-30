"""Render Drivio's storage icons from the services' own logos.

Sources: logos/<key>.svg|png|ico|jpg, downloaded by fetch_logos.py (origins and licences in logos/SOURCES.json) and
turned into flat silhouettes by logo_mask.py. Every service gets its own shape; the protocols without a logo
(WebDAV, FTP, SFTP, S3-compatible, local folder) use distinct Material Design Icons.

Two icons per service and theme, in storage/<theme>/:

  <key>.png (128 px) and <key>.small.png (32 px)
      The flat logo in grey, without a background: the storage lists of the app (the add-drive wizard, the drive
      table, the details). Light theme: a dark grey; dark theme: a light grey.

  <key>.ico (16-256 px), drive/<key>.png (256 px)
      The drive icon File Explorer shows for a mounted drive: the same logo on the Drivio tile, in Drivio's purple.
      Light theme: a pale violet tile with a deep violet logo; dark theme: the deep violet product tile with a
      lilac logo. The 16-24 px frames show the logo larger on the tile.

Run:  python render_storage.py [key ...]   (Pillow and numpy; no network; keys limit the run to those services)
"""

from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

import logo_mask

HERE = Path(__file__).resolve().parent
OUTPUT = HERE / "storage"
SUPER = 4

LIST_INK = {"light": (0x5E, 0x5E, 0x69), "dark": (0xB8, 0xB8, 0xC2)}
DRIVE = {
    "light": {"tile": (0xEE, 0xE9, 0xFF), "rim": (0xC4, 0xB6, 0xF4), "mark": (0x4B, 0x38, 0x99)},
    "dark": {"tile": (0x2A, 0x21, 0x46), "rim": (0x4A, 0x3D, 0x78), "mark": (0xC3, 0xB2, 0xFF)},
}
SMALL_SIZES = (16, 20, 24)
ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)


def fitted(mask, box):
    """The mask scaled into a box x box alpha image (the mask is already square and centred)."""
    image = Image.fromarray((np.clip(mask, 0, 1) * 255).astype(np.uint8))
    return image.resize((box, box), Image.Resampling.LANCZOS)


def list_icon(mask, pixels, theme):
    """The grey logo on a transparent square; 1 px of air at 32 px and below, 6 % above."""
    margin = 1 if pixels <= 32 else round(pixels * 0.06)
    box = pixels - 2 * margin
    alpha = fitted(mask, box)
    icon = Image.new("RGBA", (pixels, pixels), LIST_INK[theme] + (0,))
    ink = Image.new("RGBA", (box, box), LIST_INK[theme] + (255,))
    icon.paste(ink, (margin, margin), alpha)
    return icon


def drive_icon(mask, pixels, theme):
    """The logo on the Drivio tile, drawn at SUPER x and reduced."""
    colours = DRIVE[theme]
    small = pixels in SMALL_SIZES
    size = pixels * SUPER
    unit = size / 64
    icon = Image.new("RGBA", (size, size))
    draw = ImageDraw.Draw(icon)
    inset = 1 if small else 3
    draw.rounded_rectangle((inset * unit, inset * unit, (64 - inset) * unit, (64 - inset) * unit),
                           radius=(13 if small else 14) * unit, fill=colours["tile"] + (255,), outline=colours["rim"] + (255,),
                           width=round((3.4 if small else 2.2) * unit))
    box = round(size * (0.70 if small else 0.60))
    offset = (size - box) // 2
    alpha = fitted(mask, box)
    icon.paste(Image.new("RGBA", (box, box), colours["mark"] + (255,)), (offset, offset), alpha)
    return icon.resize((pixels, pixels), Image.Resampling.LANCZOS)


def write(key, mask):
    for theme in ("light", "dark"):
        folder = OUTPUT / theme
        (folder / "drive").mkdir(parents=True, exist_ok=True)
        list_icon(mask, 128, theme).save(folder / f"{key}.png", optimize=True)
        list_icon(mask, 32, theme).save(folder / f"{key}.small.png", optimize=True)
        frames = [drive_icon(mask, size, theme) for size in ICO_SIZES]
        frames[-1].save(folder / f"{key}.ico", sizes=[f.size for f in frames], append_images=frames[:-1])
        frames[-1].save(folder / "drive" / f"{key}.png", optimize=True)


def similar_pairs(masks, threshold=0.82):
    """Pairs of services whose silhouettes overlap almost entirely (intersection over union at 32 px)."""
    small = {k: np.asarray(fitted(m, 32)) > 127 for k, m in masks.items()}
    keys = sorted(small)
    pairs = []
    for i, a in enumerate(keys):
        for b in keys[i + 1:]:
            union = (small[a] | small[b]).sum()
            if union and (small[a] & small[b]).sum() / union >= threshold:
                pairs.append((a, b))
    return pairs


if __name__ == "__main__":
    import sys
    keys = sorted(p.stem for p in logo_mask.LOGOS.iterdir() if p.suffix.lower() in (".svg", ".png", ".ico", ".jpg"))
    if sys.argv[1:]:
        for key in sys.argv[1:]:
            write(key, logo_mask.load(key))
        raise SystemExit(f"{len(sys.argv) - 1} storage icons written (no likeness check for a partial run)")
    shipped = {p.stem for p in (OUTPUT / "light").glob("*.ico")}
    missing = shipped - set(keys)
    if missing:
        raise SystemExit(f"no logo for: {sorted(missing)} (run fetch_logos.py)")
    masks = {key: logo_mask.load(key) for key in keys}
    for key, mask in masks.items():
        write(key, mask)
    print(f"{len(masks)} storage icons written to {OUTPUT}")
    pairs = similar_pairs(masks)
    print("services that look alike:", ", ".join(f"{a} = {b}" for a, b in pairs) if pairs else "none")
