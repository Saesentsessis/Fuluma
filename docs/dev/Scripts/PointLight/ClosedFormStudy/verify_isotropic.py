"""Isotropic: the current closed form and the s-space candidate, float32, against the float64 brute force.

Run: python verify_isotropic.py
Columns: max / mean relative error (%) over the rays worth at least 1% of the scene's brightest, and the largest
absolute error over every ray as a fraction of the scene's brightest ("peak").
"""
import numpy as np
from reference import SCENES
from scenes32 import build, reference
from shader_emulation import *


def stats(v, ref, valid):
    v = np.where(valid, v.astype(np.float64), 0.0)
    ref = np.where(valid, ref, 0.0)
    mask = valid & (ref > 0.01 * ref.max())
    rel = np.abs(v[mask] / ref[mask] - 1) * 100
    peak = np.abs(v - ref).max() / ref.max() * 100
    return rel.max(), rel.mean(), peak


def main():
    n = 4000
    for unity in (False, True):
        for point_lamp in (False, True):
            print(f"\n=== isotropic, {'Unity falloff' if unity else 'range-scaled falloff'}, "
                  f"{'point lamp' if point_lamp else 'padded lamp'}: max % / mean % / peak % ===")
            print(f"{'scene':<14}{'range':>7}{'current':>30}{'candidate':>30}{'cand. vs current: max %':>26}")
            for scene in SCENES:
                for light_range in (1.0, 7.3, 250.0):
                    rng = np.random.default_rng(11)
                    fr, ref_in = build(scene, n, rng, light_range, point_lamp)
                    ref = reference(ref_in, 0.0, unity, point_lamp)
                    cur = current_scattering(fr, 0.0, unity)
                    new = new_iso_scattering(fr, unity)
                    a = stats(cur, ref, ref_in["valid"])
                    b = stats(new, ref, ref_in["valid"])
                    mask = ref_in["valid"] & (ref > 0.01 * ref[ref_in["valid"]].max())
                    diff = np.abs(new[mask].astype(np.float64) / cur[mask].astype(np.float64) - 1).max() * 100
                    print(f"{scene:<14}{light_range:>7g}"
                          f"{a[0]:>12.5f}/{a[1]:>8.5f}/{a[2]:>8.5f}{b[0]:>12.5f}/{b[1]:>8.5f}/{b[2]:>8.5f}{diff:>26.5f}")


if __name__ == "__main__":
    main()
