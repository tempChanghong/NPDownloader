"""Write desktop icon SVGs and an Illustrator import sheet from shared geometry."""
from pathlib import Path
from tempfile import gettempdir

ROOT = Path(__file__).resolve().parents[1]
STAGING = Path(gettempdir()) / "NPDownloader-branding"
STAGING.mkdir(exist_ok=True)

# The tilted top and right lip echo each other. The gap below the arrow
# is open through to the exterior, including on the monochrome versions.
ARROW = (
    "M39 53 H50 V26 C50 22 52 19 56 18 L72 12 "
    "C76 10.6 79 13.3 79 17.4 V53 H93 "
    "C99 53 101 59 97 63 L71.5 88 "
    "C68.5 91.1 63.6 91.1 60.5 88 L35 63 C31 59 33 53 39 53 Z"
)
DOCK = (
    "M12 83 C12 78.6 15.6 75 20 75 H22 C26.4 75 30 78.6 30 83 "
    "V94 C30 99 34 103 39 103 H89 C94 103 98 99 98 94 V85 "
    "C98 81.5 100 79 103 78 L108 76.3 C112 75 116 78 116 82.2 "
    "V95 C116 109.4 104.4 121 90 121 H38 C23.6 121 12 109.4 12 95 Z"
)
SMALL_ARROW = (
    "M38 51 H49 V24 C49 20 51 17 55 16 L71 11 "
    "C76 9.3 81 12 81 17 V51 H94 C100 51 103 58 98.5 62.5 "
    "L71 85 C68 87.7 63 87.7 60 85 L33.5 62.5 C29 58 32 51 38 51 Z"
)
SMALL_DOCK = (
    "M10 84 C10 79 14 75 19 75 H22 C27 75 31 79 31 84 V94 "
    "C31 98 34 101 38 101 H90 C94 101 97 98 97 94 V84 "
    "C97 79 101 75 106 75 H109 C114 75 118 79 118 84 V95 "
    "C118 110 106 122 91 122 H37 C22 122 10 110 10 95 Z"
)

STOPS = (
    (0, "#147D68"),
    (0.46, "#2668B2"),
    (0.65, "#766595"),
    (0.81, "#AE6D78"),
    (1, "#D97732"),
)
VARIANTS = (
    ("", "Standard", ARROW, DOCK, None),
    ("-small", "Small", SMALL_ARROW, SMALL_DOCK, None),
    ("-mono", "Dark mono", SMALL_ARROW, SMALL_DOCK, "#202E35"),
    ("-mono-light", "Light mono", SMALL_ARROW, SMALL_DOCK, "#FFFFFF"),
)


def artwork(index, arrow, dock, fill):
    gradient_id = f"family-gradient-{index}"
    definitions = ""
    if fill is None:
        stops = "".join(f'<stop offset="{offset}" stop-color="{color}"/>' for offset, color in STOPS)
        definitions = (
            f'<linearGradient id="{gradient_id}" gradientUnits="userSpaceOnUse" '
            f'x1="51" y1="17" x2="114" y2="105">{stops}</linearGradient>'
        )
        fill = f"url(#{gradient_id})"
    paths = (
        f'<path id="Arrow-{index}" fill="{fill}" d="{arrow}"/>\n'
        f'<path id="Dock-{index}" fill="{fill}" d="{dock}"/>'
    )
    return definitions, paths


def svg(width, height, view_box, content, title="NPDownloader"):
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="{view_box}">\n'
        f"<title>{title}</title>\n{content}\n</svg>\n"
    )


gradients = []
groups = []
for i, (suffix, name, arrow, dock, fill) in enumerate(VARIANTS):
    defs, paths = artwork(i, arrow, dock, fill)
    standalone = f"<defs>{defs}</defs>\n{paths}" if defs else paths
    (ROOT / f"npdownloader-logo{suffix}.svg").write_text(
        svg(1024, 1024, "0 0 128 128", standalone, f"NPDownloader · {name}"), encoding="utf-8"
    )
    gradients.append(defs)
    groups.append(f'<g id="{name.replace(" ", "-")}" transform="translate({i * 144},0)">{paths}</g>')

# Illustrator splits this import into four equal square artboards.
sheet = "<defs>" + "".join(gradients) + "</defs>\n" + "\n".join(groups)
(STAGING / "master-sheet.svg").write_text(svg(2240, 512, "0 0 560 128", sheet), encoding="utf-8")
