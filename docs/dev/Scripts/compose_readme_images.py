"""Composes the README's clip box images from the renders of the dev project's ReadmeCaptures editor script.

Render first (Editor closed, no -nographics):
    Unity.exe -batchmode -projectPath Fuluma -executeMethod ReadmeCaptures.CaptureFromCommandLine
        -readmeCaptureConfig Builds/ReadmeCaptures/captures.json
then run this from the repository root:
    python docs/dev/Scripts/compose_readme_images.py [image names...]
It reads Fuluma/Builds/ReadmeCaptures/final/*.png and writes resources/images/ClipBoxRoomComparison.jpg,
ClipBoxSetups.png, ScatteringPhase.jpg, LightProfiles.jpg and LightProfilesUnusual.jpg, 1920 pixels wide; with names
(e.g. LightProfiles.jpg), only those. LightProfiles.jpg comes from Builds/ReadmeCaptures/profiles.json (an empty scene; its renders go to
Builds/ReadmeCaptures/profiles/, read from there).
"""

import json
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

RENDERS = Path("Fuluma/Builds/ReadmeCaptures/final")
PROFILE_RENDERS = Path("Fuluma/Builds/ReadmeCaptures/profiles")
OUTPUT = Path("resources/images")
WIDTH = 1920
BAND = (38, 38, 38)
TITLE = (240, 240, 240)
SUBTITLE = (190, 190, 190)
TAG_BACKGROUND = (0, 0, 0, 170)


def font(name, size):
    return ImageFont.truetype(str(Path("C:/Windows/Fonts") / name), size)


def panel(name, size):
    folder = PROFILE_RENDERS if name.startswith("profile-") else RENDERS
    return Image.open(folder / f"{name}.png").convert("RGB").resize(size, Image.Resampling.LANCZOS)


def header(columns, column_width, height):
    """A band with a centered title and subtitle per column."""
    band = Image.new("RGB", (column_width * len(columns), height), BAND)
    draw = ImageDraw.Draw(band)
    title_font = font("segoeuib.ttf", 40)
    subtitle_font = font("segoeui.ttf", 28)
    for i, (title, subtitle) in enumerate(columns):
        center = column_width * i + column_width // 2
        draw.text((center, height * 0.36), title, font=title_font, fill=TITLE, anchor="mm")
        draw.text((center, height * 0.72), subtitle, font=subtitle_font, fill=SUBTITLE, anchor="mm")
    return band


def tag(image, text):
    """A small dark label in the panel's top-left corner."""
    overlay = Image.new("RGBA", image.size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(overlay)
    tag_font = font("segoeuib.ttf", 28)
    left, top, right, bottom = draw.textbbox((0, 0), text, font=tag_font)
    padding = 12
    draw.rounded_rectangle((14, 14, 14 + right - left + 2 * padding, 14 + bottom - top + 2 * padding), 8,
                           fill=TAG_BACKGROUND)
    draw.text((14 + padding - left, 14 + padding - top), text, font=tag_font, fill=TITLE)
    return Image.alpha_composite(image.convert("RGBA"), overlay).convert("RGB")


def grid(columns, rows, panel_size, header_height):
    """columns: (title, subtitle, [render per row]); rows: the row tags."""
    column_width, row_height = panel_size
    image = Image.new("RGB", (column_width * len(columns), header_height + row_height * len(rows)), BAND)
    image.paste(header([(c[0], c[1]) for c in columns], column_width, header_height), (0, 0))
    for c, (_, _, renders) in enumerate(columns):
        for r, render in enumerate(renders):
            image.paste(tag(panel(render, panel_size), rows[r]), (c * column_width, header_height + r * row_height))
    # Thin separators between panels.
    draw = ImageDraw.Draw(image)
    for c in range(1, len(columns)):
        draw.line((c * column_width, header_height, c * column_width, image.height), fill=BAND, width=4)
    for r in range(1, len(rows)):
        y = header_height + r * row_height
        draw.line((0, y, image.width, y), fill=BAND, width=4)
    return image


def main(names):
    OUTPUT.mkdir(parents=True, exist_ok=True)
    images = {"ClipBoxRoomComparison.jpg": room_comparison, "ClipBoxSetups.png": clip_box_setups,
              "ScatteringPhase.jpg": scattering_phase, "LightProfiles.jpg": light_profiles,
              "LightProfilesUnusual.jpg": light_profiles_unusual}
    for name in names or images:
        images[name](OUTPUT / name)
        path = OUTPUT / name
        print(f"{path}: {Image.open(path).size}, {path.stat().st_size // 1024} KB")


def room_comparison(path):
    room = grid(
        [("Without a clip box", "The glow leaks through the walls.", ["room-inside", "room-outside"]),
         ("With a Keep clip box", "The glow stays inside the room.", ["room-inside-box", "room-outside-box"])],
        ["Inside", "Outside"], (WIDTH // 2, WIDTH // 2 * 9 // 16), 130)
    room.save(path, quality=88, optimize=True, progressive=True)


def clip_box_setups(path):
    setups = grid(
        [("A room", "One Keep box", ["setup-room", "setup-room-box"]),
         ("A room with a pillar", "Keep + Subtract", ["setup-pillar", "setup-pillar-box"]),
         ("An L-shaped room", "Two Keep boxes", ["setup-lshape", "setup-lshape-box"])],
        ["Without boxes", "With boxes"], (WIDTH // 3, WIDTH // 3 * 9 // 16), 130)
    setups.save(path, optimize=True)


def scattering_phase(path):
    scattering = grid(
        [("Isotropic", "Equally bright from every side", ["scattering-isotropic-side", "scattering-isotropic-toward"]),
         ("Henyey-Greenstein", "Anisotropy 0.7: faint from the side, bright toward the lamp",
          ["scattering-hg-side", "scattering-hg-toward"])],
        ["From the side", "Looking toward the lamp"], (WIDTH // 2, WIDTH // 2 * 9 // 16), 130)
    scattering.save(path, quality=88, optimize=True, progressive=True)


def light_profiles(path):
    profiles = grid(
        [("No profile", "The Scattering settings", ["profile-point-none", "profile-spot-none"]),
         ("Curve", "Flat core, late fade; hard penumbra", ["profile-point-curve", "profile-spot-curve"]),
         ("Two-Color Gradient", "Warm core, blue edge", ["profile-point-twocolor", "profile-spot-twocolor"])],
        ["Point light", "Spot light"], (WIDTH // 3, WIDTH // 3 * 9 // 16), 130)
    profiles.save(path, quality=88, optimize=True, progressive=True)


def curve_plot(draw, box, keys, color):
    """A small plot of a curve's keys (linear between them, as the captures author them): 0..1 on both axes."""
    left, top, right, bottom = box
    draw.rectangle(box, fill=(28, 28, 28), outline=(90, 90, 90))
    points = [(left + 4 + k["x"] * (right - left - 8), bottom - 4 - k["y"] * (bottom - top - 8)) for k in keys]
    draw.line(points, fill=color, width=3, joint="curve")


def note(image, corner, title, lines, plots):
    """An annotation box: a title, lines of text, then labeled curve plots side by side; corner is "bottom-left" or
    "bottom-right" of the image."""
    overlay = Image.new("RGBA", image.size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(overlay)
    title_font, text_font, small_font = font("segoeuib.ttf", 30), font("segoeui.ttf", 24), font("segoeui.ttf", 20)
    plot_width, plot_height, gap, padding, margin = 150, 74, 14, 18, 28
    text_width = max([draw.textlength(title, font=title_font)] + [draw.textlength(line, font=text_font) for line in lines])
    width = int(max(len(plots) * (plot_width + gap) - gap, text_width)) + 2 * padding
    height = padding + 40 + 32 * len(lines) + 30 + plot_height + padding
    x = margin if corner == "bottom-left" else image.width - margin - width
    y = image.height - margin - height
    draw.rounded_rectangle((x, y, x + width, y + height), 12, fill=(0, 0, 0, 185), outline=(110, 110, 110, 255))
    draw.text((x + padding, y + padding), title, font=title_font, fill=TITLE)
    for i, line in enumerate(lines):
        draw.text((x + padding, y + padding + 44 + 32 * i), line, font=text_font, fill=SUBTITLE)
    plot_top = y + padding + 44 + 32 * len(lines) + 30
    for i, (label, keys, color) in enumerate(plots):
        left = x + padding + i * (plot_width + gap)
        draw.text((left, plot_top - 26), label, font=small_font, fill=SUBTITLE)
        curve_plot(draw, (left, plot_top, left + plot_width, plot_top + plot_height), keys, color)
    return Image.alpha_composite(image.convert("RGBA"), overlay).convert("RGB")


def light_profiles_unusual(path):
    """The capture config's "profiles-unusual" setup: a ringed two-color point light and a banded, ringed spot light."""
    config = json.loads(Path("Fuluma/Builds/ReadmeCaptures/profiles.json").read_text())
    setup = next(s for s in config["setups"] if s["name"] == "profiles-unusual")
    point, spot = setup["pointProfiles"][0], setup["spotProfiles"][0]
    green, gold, red = (90, 220, 90), (240, 200, 60), (235, 80, 70)
    image = panel("profile-unusual", (WIDTH, WIDTH * 9 // 16))
    image = note(image, "bottom-left", "Point light: Curve + Two-Color Gradient",
                 ["Radial Profile with three dips: rings", "Yellow core into a magenta edge"],
                 [("Radial Profile", point["radial"], green), ("Color Blend", point["blend"], gold)])
    image = note(image, "bottom-right", "Spot light: Spot Light Profile",
                 ["Angular Profile with two dips: rings", "Wavy Blend: cyan and red bands along the beam"],
                 [("Angular Profile", spot["angular"], green), ("Color Blend", spot["blend"], red)])
    band = header([("Light profiles", "Any curve, any two colors: the table holds them, two fetches per ray")], WIDTH, 130)
    final = Image.new("RGB", (WIDTH, band.height + image.height), BAND)
    final.paste(band, (0, 0))
    final.paste(image, (0, band.height))
    final.save(path, quality=88, optimize=True, progressive=True)


if __name__ == "__main__":
    main(sys.argv[1:])
