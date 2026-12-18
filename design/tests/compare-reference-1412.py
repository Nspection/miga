"""Compare the authored 1.4.12 crop with the user's temporary reference, in memory.

The reference image is supplied with --reference (the reviewer's temporary file);
it is never embedded or given a default path here. Neither a crop nor a
pixel-difference image is written: the report contains aggregate metrics,
colour samples, measurements and bounding boxes only. The candidate PNG is our own screenshot.
"""
from collections import deque
import argparse
import json
from pathlib import Path

import numpy as np
from PIL import Image


def components(mask, min_area):
    seen = np.zeros(mask.shape, dtype=bool)
    h, w = mask.shape
    out = []
    for y, x in zip(*np.nonzero(mask)):
        if seen[y, x]:
            continue
        queue = deque([(int(y), int(x))])
        seen[y, x] = True
        xs, ys = [], []
        while queue:
            cy, cx = queue.popleft()
            xs.append(cx)
            ys.append(cy)
            for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                ny, nx = cy + dy, cx + dx
                if 0 <= ny < h and 0 <= nx < w and mask[ny, nx] and not seen[ny, nx]:
                    seen[ny, nx] = True
                    queue.append((ny, nx))
        if len(xs) >= min_area:
            out.append({"area": len(xs), "x": min(xs), "y": min(ys),
                        "w": max(xs) - min(xs) + 1, "h": max(ys) - min(ys) + 1})
    out.sort(key=lambda item: item["area"], reverse=True)
    return out


def colour_boxes(image, rgb, tolerance, min_area, limit=6):
    arr = np.asarray(image).astype(int)
    mask = np.all(np.abs(arr - np.array(rgb)) <= tolerance, axis=2)
    return components(mask, min_area)[:limit]


def horizontal_runs(image, x, rgb, tolerance=8, y_from=180):
    arr = np.asarray(image).astype(int)
    ys = []
    for y in range(y_from, arr.shape[0]):
        if np.max(np.abs(arr[y, x] - np.array(rgb))) <= tolerance:
            ys.append(y)
    runs = []
    for y in ys:
        if not runs or y != runs[-1][1] + 1:
            runs.append([y, y])
        else:
            runs[-1][1] = y
    return runs


def landmarks(image):
    return {
        "nav_blue": colour_boxes(image, (9, 108, 187), 4, 2000, 1),
        "brand_blue": colour_boxes(image, (0, 140, 255), 4, 250, 4),
        "vps_tint": colour_boxes(image, (24, 56, 85), 4, 1000, 5),
        "list_separators_at_x600": horizontal_runs(image, 600, (70, 78, 91)),
        "samples": {name: list(image.getpixel(point)) for name, point in {
            "sidebar_bg": (30, 300), "main_bg": (500, 520), "nav_selected": (50, 100),
            "primary_button": (200, 184), "tab_tint": (230, 132),
            "row_icon_tint": (208, 250), "separator": (600, 293),
            "footer_bg": (400, 520)
        }.items()}
    }


def luminance(image):
    arr = np.asarray(image).astype(float)
    return arr[..., 0] * 0.2126 + arr[..., 1] * 0.7152 + arr[..., 2] * 0.0722


def ink_metrics(image, box, mode):
    """Bounding box, height and luminance ink mass of one text label."""
    x0, y0, x1, y1 = box
    lum = luminance(image)[y0:y1, x0:x1]
    if mode == "dark_on_blue":
        background = float(np.percentile(lum, 90))
        mass = np.clip(background - lum, 0, None)
        mask = lum < background - 35
    else:
        background = 32.0
        mass = np.clip(lum - background, 0, None)
        mask = lum > 90
    ys, xs = np.where(mask)
    if len(xs) == 0:
        return None
    return {
        "bbox": [int(xs.min() + x0), int(ys.min() + y0), int(xs.max() + x0), int(ys.max() + y0)],
        "width": int(xs.max() - xs.min() + 1),
        "height": int(ys.max() - ys.min() + 1),
        "ink_mass": round(float(mass.sum()), 1),
        "threshold_pixels": int(mask.sum()),
    }


def scrollbar_metrics(image):
    """Measure the neutral #9A9A9A overlay scrollbar, isolated from row separators."""
    arr = np.asarray(image).astype(int)[220:400, 958:970]
    neutral = arr.max(axis=2) - arr.min(axis=2) <= 2
    mask = neutral & (arr.max(axis=2) > 45) & (arr.max(axis=2) < 230)
    ys, xs = np.where(mask)
    if len(xs) == 0:
        return None
    return {
        "x": int(xs.min() + 958), "x_end": int(xs.max() + 958),
        "y": int(ys.min() + 220), "y_end": int(ys.max() + 220),
        "width": int(xs.max() - xs.min() + 1), "height": int(ys.max() - ys.min() + 1),
    }


def review_measurements(reference, candidate):
    """Review-2 regression points: colours, scrollbar and typography."""
    points = {
        "refresh_invitations_bg": (365, 190),
        "disabled_apply_bg": (15, 522),
        "sidebar_edge": (169, 280),
        "configure_bg": (900, 520),
    }
    samples = {}
    for name, point in points.items():
        r = list(reference.getpixel(point))
        c = list(candidate.getpixel(point))
        d = max(abs(r[i] - c[i]) for i in range(3))
        samples[name] = {"point": list(point), "reference": r, "candidate": c, "max_channel_delta": d}

    a = scrollbar_metrics(reference)
    b = scrollbar_metrics(candidate)
    scroll = {
        "reference": a, "candidate": b,
        "x_delta": b["x"] - a["x"] if a and b else None,
        "top_delta": b["y"] - a["y"] if a and b else None,
        "height_delta": b["height"] - a["height"] if a and b else None,
    }

    count_boxes = [(820, 252, 959, 271), (820, 319, 959, 338), (820, 386, 959, 405), (820, 453, 959, 472)]
    labels = {
        "new_invitation": ((188, 184, 343, 212), "dark_on_blue"),
        "refresh_invitations": ((350, 185, 540, 213), "light_on_dark"),
        "configure": ((880, 514, 962, 539), "light_on_dark"),
    }
    typography = {"session_counters": []}
    for index, box_rect in enumerate(count_boxes, 1):
        r = ink_metrics(reference, box_rect, "light_on_dark")
        c = ink_metrics(candidate, box_rect, "light_on_dark")
        typography["session_counters"].append({
            "row": index, "reference": r, "candidate": c,
            "height_delta": c["height"] - r["height"] if r and c else None,
            "width_delta": c["width"] - r["width"] if r and c else None,
            "ink_mass_percent_delta": round((c["ink_mass"] / r["ink_mass"] - 1) * 100, 2) if r and c else None,
        })
    for name, (box_rect, mode) in labels.items():
        r = ink_metrics(reference, box_rect, mode)
        c = ink_metrics(candidate, box_rect, mode)
        typography[name] = {
            "reference": r, "candidate": c,
            "height_delta": c["height"] - r["height"] if r and c else None,
            "width_delta": c["width"] - r["width"] if r and c else None,
            "ink_mass_percent_delta": round((c["ink_mass"] / r["ink_mass"] - 1) * 100, 2) if r and c else None,
        }

    checks = []
    for name, sample in samples.items():
        checks.append({"name": "colour:" + name, "passed": sample["max_channel_delta"] <= 2,
                       "observed": "max_channel_delta=" + str(sample["max_channel_delta"])})
    checks.append({"name": "scrollbar:x", "passed": bool(a and b and b["x"] == a["x"]),
                   "observed": "reference x=%s, candidate x=%s" % (a["x"] if a else None, b["x"] if b else None)})
    checks.append({"name": "scrollbar:height", "passed": bool(a and b and abs(b["height"] - a["height"]) <= 2),
                   "observed": "reference %spx, candidate %spx" % (a["height"] if a else None, b["height"] if b else None)})
    checks.append({"name": "scrollbar:top", "passed": bool(a and b and abs(b["y"] - a["y"]) <= 2),
                   "observed": "reference y=%s, candidate y=%s" % (a["y"] if a else None, b["y"] if b else None)})
    for row in typography["session_counters"]:
        ok = bool(row["reference"] and row["candidate"] and abs(row["height_delta"]) <= 1 and abs(row["width_delta"]) <= 3 and abs(row["ink_mass_percent_delta"]) <= 8)
        checks.append({"name": "typography:session_counters:row%d" % row["row"], "passed": ok,
                       "observed": "height_delta=%s width_delta=%s ink_mass_percent_delta=%s" % (row["height_delta"], row["width_delta"], row["ink_mass_percent_delta"])})
    for name in labels:
        row = typography[name]
        ok = bool(row["reference"] and row["candidate"] and abs(row["height_delta"]) <= 1 and abs(row["width_delta"]) <= 3 and abs(row["ink_mass_percent_delta"]) <= 8)
        checks.append({"name": "typography:" + name, "passed": ok,
                       "observed": "height_delta=%s width_delta=%s ink_mass_percent_delta=%s" % (row["height_delta"], row["width_delta"], row["ink_mass_percent_delta"])})
    return {"pixel_samples": samples, "scrollbar": scroll, "typography": typography,
            "checks": checks, "passed": all(item["passed"] for item in checks),
            "criteria": "Colour max channel delta <= 2; scrollbar x exact/top and height within 2px; label ink height within 1px, width within 3px, luminance mass within 8%."}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--reference", required=True, help="Temporary user reference PNG; no default is stored in this test")
    parser.add_argument("--candidate", required=True)
    parser.add_argument("--out", required=True)
    args = parser.parse_args()

    reference_full = Image.open(args.reference).convert("RGB")
    if reference_full.size != (1920, 1080):
        raise SystemExit("Unexpected reference size: %r" % (reference_full.size,))
    # Visible surface of the foreground window; this is geometry only and stays in memory.
    reference = reference_full.crop((522, 368, 1506, 930))
    candidate = Image.open(args.candidate).convert("RGB")
    if candidate.size != reference.size:
        raise SystemExit("Candidate must be %s, got %s" % (reference.size, candidate.size))

    ref_arr = np.asarray(reference).astype(np.int16)
    can_arr = np.asarray(candidate).astype(np.int16)
    absdiff = np.abs(ref_arr - can_arr)
    mae = float(absdiff.mean())
    within8 = float((absdiff.max(axis=2) <= 8).mean() * 100)
    within16 = float((absdiff.max(axis=2) <= 16).mean() * 100)
    fg = landmarks(reference)
    fc = landmarks(candidate)
    review = review_measurements(reference, candidate)

    delta = {}
    for key in ("nav_blue", "brand_blue", "vps_tint"):
        a, b = fg[key][0] if fg[key] else None, fc[key][0] if fc[key] else None
        if a and b:
            delta[key] = {name: b[name] - a[name] for name in ("x", "y", "w", "h")}
        else:
            delta[key] = None
    delta["separator_delta"] = None
    if len(fg["list_separators_at_x600"]) == len(fc["list_separators_at_x600"]):
        delta["separator_delta"] = [b[0] - a[0] for a, b in zip(fg["list_separators_at_x600"], fc["list_separators_at_x600"])]
    delta["samples"] = {}
    for key in fg["samples"]:
        r = fg["samples"][key]
        c = fc["samples"][key]
        delta["samples"][key] = {"reference": r, "candidate": c, "max_channel_delta": max(abs(r[i] - c[i]) for i in range(3))}

    report = {
        "scope": "Candidate screenshot compared 1:1 with reference crop (522,368)-(1506,930), 984x562. Image data is not stored.",
        "candidate": str(Path(args.candidate).resolve()),
        "metrics": {
            "mean_absolute_error_0_255": round(mae, 3),
            "within_8_per_channel_percent": round(within8, 2),
            "within_16_per_channel_percent": round(within16, 2),
            "mean_abs_diff_rgb": [round(float(absdiff[..., i].mean()), 3) for i in range(3)],
            "pixel_count": int(ref_arr.shape[0] * ref_arr.shape[1]),
        },
        "landmarks_reference": fg,
        "landmarks_candidate": fc,
        "delta_candidate_minus_reference": delta,
        "review": review,
        "limits": [
            "Reference crop is one user screenshot of a live WPF window; subpixel antialiasing and Segoe UI rasterisation differ from the browser.",
            "Text similarity is asserted separately in DOM checks; this pixel comparison does not claim OCR equivalence.",
            "Reference contains personal data and is deliberately neither copied nor embedded in the project.",
        ],
    }
    out = Path(args.out)
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"metrics": report["metrics"], "delta": delta, "reviewPassed": review["passed"],
                      "reviewChecks": review["checks"]}, ensure_ascii=False, indent=2))
    if not review["passed"]:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
