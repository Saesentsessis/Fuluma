"""Exploration (float64): which variable to place the Henyey-Greenstein samples in.

Families, all "closed-form isotropic times a constant p_c, plus a Gauss-Legendre estimate of window^2 (phase - p_c)":
    phi   nodes uniform in the airlight angle phi = atan(s / H)                    (the current shader, p_c = 1)
    psi   nodes uniform in psi = atan(w / k), w = exp(asinh(s / H)) = tan(phi / 2 + pi / 4)
          k = (1 - g) / (1 + g) flattens the phase exactly for H = h: phase dphi = 2 / (1 - g) sqrt(cos^2 + k^2 sin^2) dpsi
Run: python hg_explore.py
"""
import sys
import numpy as np
from reference import *


def gl(n):
    return np.polynomial.legendre.leggauss(n)


def quad_phi(h2, H2, s0, s1, g, unity, n, pc, iso):
    H = np.sqrt(H2)
    p0, p1 = np.arctan(s0 / H), np.arctan(s1 / H)
    c, hw = (p0 + p1) / 2, (p1 - p0) / 2
    total = 0
    for x, w in zip(*gl(n)):
        s = H * np.tan(c + x * hw)
        d2 = h2 + s * s
        total = total + w * window2(d2, unity) * (phase(s, d2, g) - pc)
    return pc * iso + total * hw / H


def quad_psi(h2, H2, s0, s1, g, unity, n, pc, iso, kappa):
    """kappa: array or scalar, the map's parameter."""
    H = np.sqrt(H2)

    def w_of(s):
        u = s / H
        q = np.sqrt(1 + u * u)
        return np.where(u < 0, 1 / (q - u), q + u)

    x0, x1 = np.arctan(w_of(s0) / kappa), np.arctan(w_of(s1) / kappa)
    c, hw = (x0 + x1) / 2, (x1 - x0) / 2
    total = 0
    for x, wt in zip(*gl(n)):
        tau = np.tan(c + x * hw)
        w = kappa * tau
        s = H * (w - 1 / w) / 2
        d2 = h2 + s * s
        jac = 2 * kappa * (1 + tau * tau) / (1 + w * w)
        total = total + wt * window2(d2, unity) * (phase(s, d2, g) - pc) * jac
    return pc * iso + total * hw / H


def run(scenes, n_rays=3000, unity=False, point_lamp=False):
    rng = np.random.default_rng(3)
    data = {}
    for name in scenes:
        r = make_rays(name, n_rays, rng)
        h2 = r["h"] ** 2
        s0, s1 = r["near"] - r["tc"], r["far"] - r["tc"]
        data[name] = (h2, padded_h2(h2, point_lamp), s0, s1)
    for g in G_VALUES[1:]:
        kappa = (1 - g) / (1 + g)
        pmin = (1 - g) / (1 + g) ** 2
        print(f"\n=== g = {g}  (unity={unity}, point_lamp={point_lamp}) mean / p99 / max % ===")
        rows = {}
        for name, (h2, H2, s0, s1) in data.items():
            ref = brute_force(h2, s0, s1, g, unity, point_lamp, panels=80)
            iso = brute_force(h2, s0, s1, 0.0, unity, point_lamp, panels=80)
            rho = np.sqrt(h2 / H2)
            keff = np.minimum(kappa / np.maximum(rho, 1e-30), 1.0)
            cands = {
                "phi5 pc1 (now)": quad_phi(h2, H2, s0, s1, g, unity, 5, 1.0, iso),
                "phi3 pc1 (now)": quad_phi(h2, H2, s0, s1, g, unity, 3, 1.0, iso),
                "psi3 k pc0": quad_psi(h2, H2, s0, s1, g, unity, 3, 0.0, iso, kappa),
                "psi4 k pc0": quad_psi(h2, H2, s0, s1, g, unity, 4, 0.0, iso, kappa),
                "psi5 k pc0": quad_psi(h2, H2, s0, s1, g, unity, 5, 0.0, iso, kappa),
                "psi3 keff pc0": quad_psi(h2, H2, s0, s1, g, unity, 3, 0.0, iso, keff),
                "psi5 keff pc0": quad_psi(h2, H2, s0, s1, g, unity, 5, 0.0, iso, keff),
                "psi3 keff pmin": quad_psi(h2, H2, s0, s1, g, unity, 3, pmin, iso, keff),
                "psi4 keff pmin": quad_psi(h2, H2, s0, s1, g, unity, 4, pmin, iso, keff),
                "psi5 keff pmin": quad_psi(h2, H2, s0, s1, g, unity, 5, pmin, iso, keff),
                "psi3 keff pc1": quad_psi(h2, H2, s0, s1, g, unity, 3, 1.0, iso, keff),
                "psi5 keff pc1": quad_psi(h2, H2, s0, s1, g, unity, 5, 1.0, iso, keff),
            }
            for k, v in cands.items():
                mx, mean, p99, peak = error_stats(v, ref)
                rows.setdefault(k, []).append(f"{mean:6.2f}/{p99:6.2f}/{mx:7.2f}")
        print(f"{'':<16}" + "".join(f"{n:>22}" for n in data))
        for k, cells in rows.items():
            print(f"{k:<16}" + "".join(f"{c:>22}" for c in cells))


if __name__ == "__main__":
    scenes = ("far", "near", "inside", "depth", "lamp", "pieces")
    run(scenes)
