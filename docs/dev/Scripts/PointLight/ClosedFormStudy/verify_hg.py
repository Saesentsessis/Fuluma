"""Henyey-Greenstein: the current closed form + Gauss-Legendre in phi (5 nodes Accurate, 3 Fast) and the candidate
(p_min * closed form + Gauss-Legendre in the rational variable t, 2 to 5 nodes), both emulated in float32 from the
fragment's inputs, against the float64 brute force.

Run: python verify_hg.py [g ...]      (default: 0.3 0.6 0.8 0.9 0.95; "summary" as the first argument prints one line per g)
Cells: mean / 99th percentile / max relative error (%) over the rays worth at least 1% of the scene's brightest.
"""
import sys
import numpy as np
from reference import SCENES
from scenes32 import build, reference
from shader_emulation import *


def stats(v, ref, valid, extra=None):
    v = np.where(valid, v.astype(np.float64), 0.0)
    ref = np.where(valid, ref, 0.0)
    mask = valid & (ref > 0.01 * ref.max())
    if extra is not None:
        mask &= extra
    if not mask.any():
        return None
    rel = np.abs(v[mask] / ref[mask] - 1) * 100
    return rel.mean(), np.percentile(rel, 99), rel.max()


def cell(s):
    return "          -          " if s is None else f"{s[0]:6.2f}/{s[1]:6.2f}/{s[2]:6.2f}"


def candidates(fr, g, unity):
    out = {"now 5 (Accurate)": current_scattering(fr, g, unity, 5),
           "now 3 (Fast)": current_scattering(fr, g, unity, 3)}
    for n in (2, 3, 4, 5):
        out[f"new {n}"] = new_hg_scattering(fr, g, unity, n)
    return out


def table(gs, unity, point_lamp, light_range, n=4000):
    for g in gs:
        print(f"\n=== g = {g}, {'Unity' if unity else 'range-scaled'} falloff, {'point' if point_lamp else 'padded'} lamp, "
              f"range {light_range:g}: mean / p99 / max % ===")
        rows = {}
        cols = []
        for scene in SCENES:
            rng = np.random.default_rng(11)
            fr, ref_in = build(scene, n, rng, light_range, point_lamp)
            ref = reference(ref_in, g, unity, point_lamp)
            cands = candidates(fr, g, unity)
            if scene == "lamp":
                h = np.sqrt(ref_in["h2"])
                for lo, hi in ((1e-6, 1e-3), (1e-3, 2e-2), (2e-2, 1e-1)):
                    cols.append(f"lamp h<{hi:g}")
                    for k, v in cands.items():
                        rows.setdefault(k, []).append(cell(stats(v, ref, ref_in["valid"], (h >= lo) & (h < hi))))
            else:
                cols.append(scene)
                for k, v in cands.items():
                    rows.setdefault(k, []).append(cell(stats(v, ref, ref_in["valid"])))
        print(f"{'':<18}" + "".join(f"{c:>21}" for c in cols))
        for k, cells in rows.items():
            print(f"{k:<18}" + "".join(f"{c:>21}" for c in cells))


def summary(gs, n=3000):
    """One line per g and method: the mean of the scenes' mean errors and the worst scene's p99, over both lamps and both
    falloffs (lamp-core rays, h < 0.02 range, in their own columns)."""
    print(f"{'g':>5} {'method':<18}{'mean of means %':>16}{'worst p99 %':>13}{'worst max %':>13}"
          f"{'core mean %':>13}{'core max %':>12}")
    for g in gs:
        acc = {}
        for unity in (False, True):
            for point_lamp in (False, True):
                for scene in SCENES:
                    rng = np.random.default_rng(11)
                    fr, ref_in = build(scene, n, rng, 7.3, point_lamp)
                    ref = reference(ref_in, g, unity, point_lamp)
                    h = np.sqrt(ref_in["h2"])
                    core = h < 0.02
                    for k, v in candidates(fr, g, unity).items():
                        a = acc.setdefault(k, dict(means=[], p99=[], mx=[], cmean=[], cmax=[]))
                        s = stats(v, ref, ref_in["valid"], ~core)
                        if s is not None:
                            a["means"].append(s[0]); a["p99"].append(s[1]); a["mx"].append(s[2])
                        s = stats(v, ref, ref_in["valid"], core)
                        if s is not None and scene.startswith("lamp"):
                            a["cmean"].append(s[0]); a["cmax"].append(s[2])
        for k, a in acc.items():
            print(f"{g:>5} {k:<18}{np.mean(a['means']):>16.2f}{np.max(a['p99']):>13.2f}{np.max(a['mx']):>13.2f}"
                  f"{np.mean(a['cmean']):>13.2f}{np.max(a['cmax']):>12.2f}")
        print()


if __name__ == "__main__":
    args = sys.argv[1:]
    if args and args[0] == "summary":
        summary([float(a) for a in args[1:]] or [0.1, 0.2, 0.3, 0.45, 0.6, 0.8, 0.9, 0.95])
    else:
        gs = [float(a) for a in args] or [0.3, 0.6, 0.8, 0.9, 0.95]
        table(gs, False, False, 7.3)
