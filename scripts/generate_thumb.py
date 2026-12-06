#!/usr/bin/env python3
"""Generate the plugin thumbnail for StrmAssistantLite.

The picture is drawn from scratch here - no upstream asset is reused. Run:

    python3 scripts/generate_thumb.py
"""

import os
from PIL import Image, ImageDraw, ImageFont

W, H = 2490, 1390
OUT = os.path.join(os.path.dirname(__file__), "..", "StrmAssistant", "Properties", "thumb.png")

FONT_BOLD = "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"
FONT_REG = "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"

TOP = (16, 22, 33)
BOTTOM = (28, 48, 66)
ACCENT = (94, 214, 226)
ACCENT_2 = (86, 132, 255)
TEXT = (240, 245, 250)
MUTED = (150, 168, 184)


def gradient(size, top, bottom):
    img = Image.new("RGB", size, top)
    draw = ImageDraw.Draw(img)
    for y in range(size[1]):
        ratio = y / max(1, size[1] - 1)
        color = tuple(int(round(top[i] + (bottom[i] - top[i]) * ratio)) for i in range(3))
        draw.line([(0, y), (size[0], y)], fill=color)
    return img


def main():
    img = gradient((W, H), TOP, BOTTOM).convert("RGBA")
    draw = ImageDraw.Draw(img, "RGBA")

    # Soft diagonal glow in the upper right corner.
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    gdraw = ImageDraw.Draw(glow)
    for i in range(70, 0, -1):
        alpha = int(2 + 46 * (1 - i / 70))
        gdraw.ellipse(
            [W - 900 - i * 6, -700 - i * 6, W + 700 + i * 6, 700 + i * 6],
            fill=(94, 214, 226, alpha),
        )
    img = Image.alpha_composite(img, glow)
    draw = ImageDraw.Draw(img, "RGBA")

    # Monogram tile.
    tile = (180, 470, 700, 990)
    draw.rounded_rectangle(tile, radius=52, fill=(94, 214, 226, 36), outline=(94, 214, 226, 200), width=6)
    draw.rounded_rectangle(
        (tile[0] + 26, tile[1] + 26, tile[2] - 26, tile[3] - 26),
        radius=40,
        fill=(94, 214, 226, 30),
    )
    mono = ImageFont.truetype(FONT_BOLD, 240)
    text = "SA"
    box = draw.textbbox((0, 0), text, font=mono)
    draw.text(
        ((tile[0] + tile[2] - (box[2] - box[0])) / 2, (tile[1] + tile[3] - (box[3] - box[1])) / 2 - 18),
        text,
        font=mono,
        fill=TEXT,
    )

    # Title block.
    title_font = ImageFont.truetype(FONT_BOLD, 168)
    sub_font = ImageFont.truetype(FONT_REG, 66)
    small_font = ImageFont.truetype(FONT_REG, 48)

    draw.text((820, 520), "Strm Assistant", font=title_font, fill=TEXT)
    draw.text((826, 720), "Emby \u5e93\u91cc\u589e\u5f3a\u63d2\u4ef6", font=sub_font, fill=ACCENT)
    draw.text((826, 826), "Lite build \u00b7 Emby 4.10 stable", font=small_font, fill=MUTED)

    # Accent bar and footer.
    draw.rounded_rectangle((820, 940, 1500, 948), radius=4, fill=ACCENT_2)
    draw.text((820, 1010), "github.com/Shiyi9720/StrmAssistant-Enhanced", font=small_font, fill=MUTED)

    # Corner frame.
    draw.rectangle([(0, 0), (W - 1, H - 1)], outline=(94, 214, 226, 60), width=4)

    out = os.path.normpath(OUT)
    img.convert("RGBA").save(out, format="PNG", optimize=True)
    print("written:", out, os.path.getsize(out), "bytes")


if __name__ == "__main__":
    main()
