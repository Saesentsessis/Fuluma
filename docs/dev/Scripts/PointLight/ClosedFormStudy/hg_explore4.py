"""Exploration 4 (float64): the same rational variable from the TRUE angle (h, not the padded H):
    w = (s + d) / h = tan(phi' / 2 + pi / 4),  t = w / (w + k),  k = min(kappa, kscale * h / H)
In it the phase is rational in the node (cos = (1 - w^2) / (1 + w^2)): no rsqrt of the distance per sample.
Control variate p_min, samples' interval cut at s = m h. Scans N, m, kscale."""
import sys
import numpy as np
from reference import *
from hg_explore import quad_phi, gl
from hg_explore2 import stats


def quad_true(h2, H2, s0, s1, g, unity, n, pc, iso, kappa, cut, kscale=1.0, hmin=1e-5):
    h = np.maximum(np.sqrt(h2), hmin)
    H = np.sqrt(H2)
    k = np.minimum(kappa, kscale * h / H)
    delta = H2 - h * h
    s1c = s1 if cut is None else np.maximum(np.minimum(s1, cut * h), s0)

    def t_of(s):
        q = np.sqrt(h * h + s * s) + np.abs(s)
        return np.where(s < 0, h / (h + k * q), q / (q + k * h))

    t0, t1 = t_of(s0), t_of(s1c)
    c, hw = (t0 + t1) / 2, (t1 - t0) / 2
    total = 0
    for x, wt in zip(*gl(n)):
        t = c + x * hw
        P, Q = k * t, 1 - t
        X = P * P + Q * Q
        PQ2 = (P * Q) ** 2
        d2 = h * h / 4 * X * X / PQ2
        D2 = d2 + delta
        cos = (Q * Q - P * P) / X
        ph = (1 - g * g) / (1 + g * g - 2 * g * cos) ** 1.5
        meas = h * k / 2 * X / (D2 * PQ2)       # ds / (D^2 dt)
        total = total + wt * window2(d2, unity) * (ph - pc) * meas
    return pc * iso + total * hw


def run(gs, scenes, unity=False, point_lamp=False, n_rays=3000, variants=None):
    rng = np.random.default_rng(3)
    data = {name: make_rays(name, n_rays, rng) for name in scenes}
    for g in gs:
        kappa = (1 - g) / (1 + g)
        pmin = (1 - g) / (1 + g) ** 2
        print(f"\n=== g = {g}  (unity={unity}, point_lamp={point_lamp}) mean / p99 / max % ===")
        rows = {}
        cols = []
        for name, r in data.items():
            h2 = r["h"] ** 2
            s0, s1 = r["near"] - r["tc"], r["far"] - r["tc"]
            H2 = padded_h2(h2, point_lamp)
            ref = brute_force(h2, s0, s1, g, unity, point_lamp, panels=80)
            iso = brute_force(h2, s0, s1, 0.0, unity, point_lamp, panels=80)
            cands = {"phi5 pc1 (now)": quad_phi(h2, H2, s0, s1, g, unity, 5, 1.0, iso),
                     "phi3 pc1 (now)": quad_phi(h2, H2, s0, s1, g, unity, 3, 1.0, iso)}
            for (n, m, ks) in variants:
                cands[f"T{n} cut{m:g} ks{ks:g}"] = quad_true(h2, H2, s0, s1, g, unity, n, pmin, iso, kappa, m, ks)
            if name.startswith("lamp"):
                bins = [(1e-6, 1e-4), (1e-4, 1e-3), (1e-3, 4e-3), (4e-3, 2e-2), (2e-2, 1e-1)]
                for lo, hi in bins:
                    cols.append(f"{name} h<{hi:g}")
                    mask = (r["h"] >= lo) & (r["h"] < hi)
                    for k, v in cands.items():
                        rows.setdefault(k, []).append(stats(v, ref, mask))
            else:
                cols.append(name)
                for k, v in cands.items():
                    rows.setdefault(k, []).append(stats(v, ref))
        print(f"{'':<22}" + "".join(f"{n:>21}" for n in cols))
        for k, cells in rows.items():
            print(f"{k:<22}" + "".join(f"{c:>21}" for c in cells))


if __name__ == "__main__":
    gs = [float(a) for a in sys.argv[1:]] or [0.3, 0.6, 0.8, 0.95]
    variants = [(n, m, ks) for n in (2, 3, 4) for m in (1.0, 2.0, 4.0) for ks in (0.5, 1.0, 2.0)]
    run(gs, ("far", "inside", "depth", "depth_inside", "pieces", "lamp"), variants=variants)
