"""Finish Illustrator exports, assemble Windows ICO frames, and validate the assets."""
import io
import json
import struct
from pathlib import Path
from tempfile import gettempdir
from xml.etree import ElementTree

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[1]
EXPORTS = Path(gettempdir()) / "NPDownloader-branding"
PNG = ROOT / "png"
PNG.mkdir(exist_ok=True)
SMALL = (16, 20, 24, 32, 48, 64)
ICO_SIZES = (*SMALL, 128, 256)

for variant, sizes in (
    ("standard", (96, 128, 256, 512, 1024)),
    ("small", (*SMALL, 256)),
    ("mono", (*SMALL, 256)),
    ("mono-light", (*SMALL, 256)),
):
    for size in sizes:
        with Image.open(EXPORTS / f"{variant}-{size}.png") as original:
            image = original.convert("RGBA")
        resolution = 4 * size if size <= 64 else size
        assert image.size == (resolution, resolution), (variant, size, image.size)
        if size <= 64:
            # Average 4x coverage without a sharpening halo in the transparent gap.
            image = image.resize((size, size), Image.Resampling.BOX)
        alpha = image.getchannel("A")
        assert alpha.getextrema() == (0, 255)
        assert all(alpha.getpixel(p) == 0 for p in [(0, 0), (0, size-1), (size-1, 0), (size-1, size-1)])
        suffix = "" if variant == "standard" or (variant == "small" and size in SMALL) else f"-{variant}"
        image.save(PNG / f"npdownloader{suffix}-{size}.png")


def dib(image):
    size = image.width
    stride = ((size + 31) // 32) * 4
    mask = bytearray(stride * size)
    flipped = image.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
    alpha = flipped.getchannel("A")
    for y in range(size):
        for x in range(size):
            if alpha.getpixel((x, y)) == 0:
                mask[y * stride + x // 8] |= 1 << (7 - x % 8)
    pixels = flipped.tobytes("raw", "BGRA")
    header = struct.pack("<IiiHHIIiiII", 40, size, 2 * size, 1, 32, 0, len(pixels) + len(mask), 0, 0, 0, 0)
    return header + pixels + mask


entries = []
payloads = []
offset = 6 + 16 * len(ICO_SIZES)
for size in ICO_SIZES:
    file = PNG / f"npdownloader-{size}.png"
    with Image.open(file) as png:
        payload = file.read_bytes() if size >= 128 else dib(png)
    entries.append(struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(payload), offset))
    payloads.append(payload)
    offset += len(payload)

ico_path = ROOT / "npdownloader.ico"
ico_path.write_bytes(struct.pack("<HHH", 0, 1, len(ICO_SIZES)) + b"".join(entries + payloads))
ico_checks = {}
with Image.open(ico_path) as ico:
    assert ico.ico.sizes() == {(size, size) for size in ICO_SIZES}
    for size in ICO_SIZES:
        with Image.open(PNG / f"npdownloader-{size}.png") as png:
            frame = ico.ico.getimage((size, size)).convert("RGBA")
            assert frame.tobytes() == png.tobytes(), size
        column = [frame.getpixel((size // 2, y))[3] for y in range(size)]
        gap = min(column[int(size * 0.70):int(size * 0.80)])
        assert gap == 0, (size, gap)
        ico_checks[size] = {"exact_rgba_match": True, "gap_alpha_min": gap, "variant": "small" if size in SMALL else "standard"}

svg_checks = {}
for file in sorted(ROOT.glob("npdownloader-logo*.svg")):
    svg = ElementTree.parse(file).getroot()
    tags = [element.tag.split("}")[-1] for element in svg.iter()]
    assert tags.count("path") == 2 and not {"image", "rect", "filter", "mask"} & set(tags)
    colors = [element.attrib["stop-color"] for element in svg.iter() if element.tag.endswith("}stop")]
    if "mono" not in file.name:
        assert colors[0] == "#147D68" and colors[1] == "#2668B2" and colors[-1] == "#D97732"
    svg_checks[file.name] = {"paths": 2, "embedded_images": 0, "gradient_stops": colors}
(ROOT / "source" / "validation.json").write_text(
    json.dumps({"ico_frames": ico_checks, "svg": svg_checks}, indent=2) + "\n", encoding="utf-8"
)

# Comparison and actual-size checks use the delivered PNG files.
preview = Image.new("RGB", (1360, 934), "#F2F5F8")
draw = ImageDraw.Draw(preview)
regular = "C:/Windows/Fonts/msyh.ttc"
bold = "C:/Windows/Fonts/msyhbd.ttc"


def label(x, y, value, size, color="#182534", strong=False):
    draw.text((x, y), value, font=ImageFont.truetype(bold if strong else regular, size), fill=color)


def panel(x0, y0, x1, y1, color):
    draw.rounded_rectangle((x0, y0, x1, y1), radius=16, fill=color)


def paste(file, x, y, size=None):
    with Image.open(file) as original:
        icon = original.convert("RGBA")
    if size is not None:
        icon = icon.resize((size, size), Image.Resampling.LANCZOS)
    preview.paste(icon, (x, y), icon)


label(44, 28, "NPDownloader", 39, strong=True)
label(46, 90, "三款产品色汇入下载托盘", 19, "#526578")

panel(44, 140, 510, 528, "#FFFFFF")
panel(524, 140, 990, 528, "#202E35")
for x, fg in [(44, "#182534"), (524, "#FFFFFF")]:
    label(x + 22, 158, "浅色背景" if x == 44 else "深色背景", 17, fg)
    paste(PNG / "npdownloader-256.png", x + 105, 200)

panel(1004, 140, 1316, 528, "#E7EDF4")
label(1024, 158, "渐变来源", 20, strong=True)
for index, (repo, basename, color) in enumerate([
    ("NPEduTools", "npedutools", "#147D68"),
    ("NPEduConsole", "npeduconsole", "#2668B2"),
    ("NPClassworks", "npclassworks", "#D97732"),
]):
    y = 207 + index * 91
    source = ROOT.parents[2] / repo / "images" / "branding" / "png" / f"{basename}-256.png"
    paste(source, 1024, y, 59)
    label(1098, y + 3, repo, 16, strong=True)
    label(1098, y + 29, color, 14, "#526578")

label(44, 553, "简化版与单色版", 25, strong=True)
label(272, 563, "图标以 1:1 像素合成，请在图片查看器中按 100% 查看", 15, "#526578")
for y, bg, fg, mono in [(604, "#FFFFFF", "#182534", "mono"), (751, "#202E35", "#FFFFFF", "mono-light")]:
    panel(44, y, 1316, y + 131, bg)
    label(65, y + 13, "彩色", 15, fg)
    label(700, y + 13, "单色", 15, fg)
    for start, prefix in [(126, "npdownloader"), (756, f"npdownloader-{mono}")]:
        for i, size in enumerate(SMALL):
            x = start + 88 * i
            paste(PNG / f"{prefix}-{size}.png", x + (64 - size) // 2, y + 30 + (64 - size) // 2)
            label(x + 22, y + 105, str(size), 12, fg)
preview.save(ROOT / "npdownloader-preview.png")
