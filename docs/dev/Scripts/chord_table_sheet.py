"""Contact sheet of the point light chord table: one table baked by every column layout and every bake path.

Input: the raw tables PointLightChordTableGpuBakeTests.Preview_SavesEveryLayoutAndBakePath saves (run it with
FULUMA_TEST_IMAGE_DIR set): chord_{layout}_{path}.bin, rows x columns x RG float32, row-major from row 0.

Usage: python chord_table_sheet.py <directory> [output.png] [rows]

Cells: R (from the chord's start) in red, G (from its end) in green, log scale over 6 decades below the largest value of
every table; row 0 (the ray through the lamp) at the bottom, as Unity previews textures. The last column shows the CPU
table's R divided by its row's total (where each row's glow sits along its columns), in gray. GPU cells name their largest
difference to the CPU bake, in percent of the table's peak.
"""
import os
import sys

import numpy as np
from PIL import Image, ImageDraw, ImageFont

LAYOUTS = [
    ("FastAngleColumns", "Fast Angle Columns", "x = tan(phi / 2), every row the same"),
    ("AccurateChordColumns", "Accurate Chord Columns", "x = asinh(u / k) / asinh(u_b / k)"),
    ("LogChordColumns", "Log Chord Columns", "x = log(1 + |u| / k) / log(1 + u_b / k)"),
    ("SqrtChordColumns", "Sqrt Chord Columns", "x = sqrt(|u| / u_b)"),
]
PATHS = [("cpu", "CPU (Burst job)"), ("compute", "GPU compute"), ("raster", "GPU raster (triangle)")]
DECADES = 6.0
ZOOM = 2


def font(size):
    for name in ("segoeui.ttf", "arial.ttf", "DejaVuSans.ttf"):
        try:
            return ImageFont.truetype(name, size)
        except OSError:
            pass
    return ImageFont.load_default()


def load(directory, layout, path, rows):
    file = os.path.join(directory, f"chord_{layout}_{path}.bin")
    if not os.path.exists(file):
        return None
    values = np.fromfile(file, dtype=np.float32)
    columns = values.size // (2 * rows)
    return values.reshape(rows, columns, 2).astype(np.float64)


def log_image(table, peak):
    low = np.log10(peak) - DECADES
    scaled = (np.log10(np.maximum(table, 1e-30)) - low) / DECADES
    rgb = np.zeros(table.shape[:2] + (3,))
    rgb[..., 0:2] = np.clip(scaled, 0.0, 1.0)
    return to_image(rgb)


def share_image(table):
    total = table[:, -1:, 0]
    share = np.where(total > 0.0, table[..., 0] / np.maximum(total, 1e-30), 0.0)
    return to_image(np.repeat(np.clip(share, 0.0, 1.0)[..., None], 3, axis=2))


def to_image(rgb):
    pixels = (np.flipud(rgb) * 255.0 + 0.5).astype(np.uint8)
    image = Image.fromarray(pixels, "RGB")
    return image.resize((image.width * ZOOM, image.height * ZOOM), Image.NEAREST)


def main():
    directory = sys.argv[1]
    output = sys.argv[2] if len(sys.argv) > 2 else os.path.join(directory, "chord_table_sheet.png")
    rows = int(sys.argv[3]) if len(sys.argv) > 3 else 128

    tables = {(layout, path): load(directory, layout, path, rows) for layout, _, _ in LAYOUTS for path, _ in PATHS}
    peak = max(float(t.max()) for t in tables.values() if t is not None)
    columns = next(t for t in tables.values() if t is not None).shape[1]

    cell_w, cell_h = columns * ZOOM, rows * ZOOM
    label_w, header_h, caption_h, gap = 330, 64, 26, 14
    sheet_w = label_w + 4 * (cell_w + gap)
    sheet_h = header_h + len(LAYOUTS) * (cell_h + caption_h + gap) + 70
    sheet = Image.new("RGB", (sheet_w, sheet_h), (24, 24, 28))
    draw = ImageDraw.Draw(sheet)
    title, big, small = font(24), font(19), font(15)

    draw.text((16, 10), f"Point light chord table, {rows} x {columns}, g 0.6, range-scaled falloff, lamp radius 0.02",
              fill=(235, 235, 235), font=title)
    headers = [name for _, name in PATHS] + ["CPU: R / row total"]
    for i, header in enumerate(headers):
        draw.text((label_w + i * (cell_w + gap), 38), header, fill=(235, 235, 235), font=big)

    for row_index, (layout, name, formula) in enumerate(LAYOUTS):
        top = header_h + row_index * (cell_h + caption_h + gap)
        draw.text((16, top + cell_h // 2 - 24), name, fill=(235, 235, 235), font=big)
        draw.text((16, top + cell_h // 2 + 2), formula, fill=(170, 170, 170), font=small)
        cpu = tables[(layout, "cpu")]
        for i, (path, _) in enumerate(PATHS):
            left = label_w + i * (cell_w + gap)
            table = tables[(layout, path)]
            if table is None:
                draw.rectangle((left, top, left + cell_w, top + cell_h), outline=(90, 90, 90))
                draw.text((left + 12, top + cell_h // 2), "not baked (unsupported)", fill=(170, 170, 170), font=small)
                continue
            sheet.paste(log_image(table, peak), (left, top))
            caption = f"{layout} / {path}"
            if path != "cpu" and cpu is not None:
                caption += f": max difference to CPU {np.abs(table - cpu).max() / peak * 100.0:.3f}% of the peak"
            draw.text((left, top + cell_h + 3), caption, fill=(170, 170, 170), font=small)
        left = label_w + 3 * (cell_w + gap)
        if cpu is not None:
            sheet.paste(share_image(cpu), (left, top))
            draw.text((left, top + cell_h + 3), f"{layout} / cpu: 0 black, 1 white", fill=(170, 170, 170), font=small)

    legend_top = sheet_h - 62
    draw.text((16, legend_top), "Red: R, accumulated from the chord's start. Green: G, from its end (yellow: both). "
              f"Log scale over {DECADES:.0f} decades below the peak.", fill=(200, 200, 200), font=small)
    draw.text((16, legend_top + 22), "Bottom row: rays through the lamp (h = 0); top row: rays grazing the sphere. "
              "Columns: x from -1 (left, the chord's start) to 1 (right). u = s / H, u_b = the sphere's edge, k = 0.25.",
              fill=(200, 200, 200), font=small)
    sheet.save(output)
    print(output)


if __name__ == "__main__":
    main()
