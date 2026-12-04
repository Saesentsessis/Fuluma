"""Exploration 3 (float64): the rational variable t = w / (w + k) (a rational stand-in for psi: both map w in (0, inf)
to a bounded interval with density ~ 1 / (1 + (w/k)^2)), against psi and y. Options: constant control variate p_c,
cut of the samples' interval at s = m h."""
import sys
import numpy as np
from reference import *
from hg_explore import quad_phi, quad_psi, gl
from hg_explore2 import quad_y, w_of, stats


def quad_t(h2, H2, s0, s1, g, unity, n, pc, iso, k, cut=None):
    """Gauss-Legendre in t over [t(s0), t(min(s1, cut h))] of window^2 (phase - pc)."""
    H = np.sqrt(H2)
    h = np.sqrt(h2)
    s1c = s1 if cut is None else np.maximum(np.minimum(s1, cut * h), s0)
    w0, w1 = w_of(s0, H), w_of(s1c, H)
    t0, t1 = w0 / (w0 + k), w1 / (w1 + k)
    c, hw = (t0 + t1) / 2, (t1 - t0) / 2
    total = 0
    for x, wt in zip(*gl(n)):
        t = c + x * hw
        w = k * t / (1 - t)
        s = H * (w - 1 / w) / 2
        d2 = h2 + s * s
        jac = 2 * k / ((1 - t) ** 2 + (k * t) ** 2)
        total = total + wt * window2(d2, unity) * (phase(s, d2, g) - pc) * jac
    return pc * iso + total * hw / H


def run(gs, scenes, unity=False, point_lamp=False, n_rays=3000):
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
            rho = np.sqrt(h2 / H2)
            keff = np.minimum(kappa / np.maximum(rho, 1e-30), 1.0)
            cands = {"phi5 pc1 (now)": quad_phi(h2, H2, s0, s1, g, unity, 5, 1.0, iso),
                     "phi3 pc1 (now)": quad_phi(h2, H2, s0, s1, g, unity, 3, 1.0, iso)}
            for n in (3, 4, 5):
                cands[f"psi{n} keff pc0"] = quad_psi(h2, H2, s0, s1, g, unity, n, 0.0, iso, keff)
            for n in (2, 3, 4, 5):
                cands[f"t{n} keff pc0"] = quad_t(h2, H2, s0, s1, g, unity, n, 0.0, iso, keff)
            for n in (2, 3, 4, 5):
                for m in (1.0, 4.0):
                    cands[f"t{n} keff pmin cut{m:g}"] = quad_t(h2, H2, s0, s1, g, unity, n, pmin, iso, keff, m)
            for n in (3,):
                for m in (4.0,):
                    cands[f"y{n} keff pmin cut{m:g}"] = quad_y(h2, H2, s0, s1, g, unity, n, pmin, iso, keff, m)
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
    run(gs, ("far", "inside", "depth", "depth_inside", "pieces", "lamp"))
