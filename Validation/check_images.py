"""Compare Godot captures with supersampled references. Requires NumPy and Pillow."""
from pathlib import Path
import sys

import numpy as np
from PIL import Image


def rgb(path):
    return np.asarray(Image.open(path).convert("RGB"), dtype=np.float32)


def downsample_reference(image, size):
    scene = image / 255
    scene = np.where(scene <= 0.04045, scene / 12.92, ((scene + 0.055) / 1.055) ** 2.4)
    scene = scene.reshape(size, 4, size, 4, 3).mean(axis=(1, 3))
    return 255 * np.where(scene <= 0.0031308, scene * 12.92, 1.055 * scene ** (1 / 2.4) - 0.055)


def errors(image, reference, edges):
    delta = (image - reference) ** 2
    return np.sqrt(delta.mean()), np.sqrt(delta[edges].mean())


def main(directory):
    print("size  yaw  RAVG RGB/edge RMSE  compiled RGB/edge RMSE (8-bit levels)")
    passed = True
    for size in (32, 64, 96, 128, 192, 512):
        for yaw in (0, 55, 75):
            suffix = f"-{size}-{yaw}.png"
            target = downsample_reference(rgb(directory / ("supersampled" + suffix)), size)
            edges = np.zeros((size, size), dtype=bool)
            horizontal = np.abs(np.diff(target, axis=1)).max(axis=2) > 8
            vertical = np.abs(np.diff(target, axis=0)).max(axis=2) > 8
            edges[:, :-1] |= horizontal
            edges[:, 1:] |= horizontal
            edges[:-1] |= vertical
            edges[1:] |= vertical
            old = errors(rgb(directory / ("ravg" + suffix)), target, edges)
            new = errors(rgb(directory / ("compiled" + suffix)), target, edges)
            print(f"{size:4}  {yaw:3}  {old[0]:6.2f} / {old[1]:5.2f}       {new[0]:6.2f} / {new[1]:5.2f}")
            # Allow one quarter of a readback level for GPU/backend variation.
            passed &= all(b <= a + 0.25 for a, b in zip(old, new))

    actual = Image.open(directory / "fill-cases.png").getchannel("A")
    oracle = Image.open(directory / "svg-oracle.png").getchannel("A")
    target = oracle.resize(actual.size, Image.Resampling.BOX)
    delta = np.abs(np.asarray(actual, dtype=float) - np.asarray(target))
    print(f"SVG fixture alpha MAE {delta.mean():.3f}, RMSE {np.sqrt((delta**2).mean()):.3f}")
    # The face-on box covers exactly sixteen periods. At these rotations its
    # analytically filtered interior also rounds to half opacity within one level.
    for angle in (0, 25, 170):
        image = Image.open(directory / f"repeat-{angle}.png").getchannel("A")
        alpha = np.asarray(image, dtype=float)[16:48, 16:48]
        maximum_error = np.abs(alpha - 127.5).max()
        print(f"Repeat gradient at {angle / 10:g} degrees: maximum alpha error {maximum_error:.2f}")
        passed &= maximum_error <= 1.5
    if not passed or delta.mean() > 1 or np.sqrt((delta**2).mean()) > 4:
        raise SystemExit("Image comparison exceeded its tolerance.")


if __name__ == "__main__":
    main(Path(sys.argv[1]))
