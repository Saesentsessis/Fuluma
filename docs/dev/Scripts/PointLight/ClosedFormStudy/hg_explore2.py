"""Exploration 2 (float64): the algebraic variable y = sin(psi) = w / sqrt(w^2 + k^2), a constant control variate p_c
(p_min = the phase's back-scattering value), and the samples' interval cut at s = m * h. Error by scene and by h."""
import numpy as np
from reference import *
from hg_explore import quad_phi, quad_psi, gl


def w_of(s, H):
    u = s / H
    q = np.sqrt(1 + u * u)
    return np.where(u < 0, 1 / (q - u), q + u)


def quad_y(h2, H2, s0, s1, g, unity, n, pc, iso, kappa, cut=None):
    H = np.sqrt(H2)
    h = np.sqrt(h2)
    s1c = s1 if cut is None else np.maximum(np.minimum(s1, cut * h), s0)
    y0 = w_of(s0, H); y0 = y0 / np.sqrt(y0 * y0 + kappa * kappa)
    y1 = w_of(s1c, H); y1 = y1 / np.sqrt(y1 * y1 + kappa * kappa)
    c, hw = (y0 + y1) / 2, (y1 - y0) / 2
    total = 0
    for x, wt in zip(*gl(n)):
        y = c + x * hw
        z = y * y
        t = 1 / np.sqrt(z * (1 - z))
        s = H / (2 * kappa) * ((1 + kappa * kappa) * z - 1) * t
        d2 = h2 + s * s
        jac = 2 * kappa * y * t / (1 - (1 - kappa * kappa) * z)
        total = total + wt * window2(d2, unity) * (phase(s, d2, g) - pc) * jac
    return pc * iso + total * hw / H


def stats(v, ref, mask=None):
    m = ref > 0.01 * ref.max()
    if mask is not None:
        m = m & mask
    if not m.any():
        return "      -      "
    rel = np.abs(v[m] / ref[m] - 1) * 100
    return f"{rel.mean():6.2f}/{np.percentile(rel, 99):6.2f}/{rel.max():6.2f}"


def run(gs, scenes, unity=False, point_lamp=False, n_rays=3000, cuts=(4.0,)):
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
            for n in (2, 3, 4, 5):
                cands[f"psi{n} keff pc0"] = quad_psi(h2, H2, s0, s1, g, unity, n, 0.0, iso, keff)
            for n in (2, 3, 4, 5):
                for m in cuts:
                    cands[f"y{n} keff pmin cut{m:g}"] = quad_y(h2, H2, s0, s1, g, unity, n, pmin, iso, keff, m)
            cands["y3 keff pmin nocut"] = quad_y(h2, H2, s0, s1, g, unity, 3, pmin, iso, keff, None)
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
    import sys
    gs = [float(a) for a in sys.argv[1:]] or [0.3, 0.6, 0.8, 0.95]
    run(gs, ("far", "inside", "depth", "depth_inside", "pieces", "lamp"))
