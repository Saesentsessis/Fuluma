"""Henyey-Greenstein Fast (2 samples): the shipped chord-end mapping (two divisions, t0 = h / D0 and t1 = h / D1) against
the cheaper one (one reciprocal of D0 D1 for both ends; the samples' center and half width straight from it:
center = h (D0 + D1) / (2 D0 D1), half width = h k (e0 - e1) / (2 D0 D1)), both emulated in float32, against the
float64 brute force. Also the two forms against each other (float32 rounding only) and at extreme ranges.

Run: python verify_hg_fast.py [summary|ranges] [g ...]
"""
import sys
import numpy as np
from reference import SCENES
from scenes32 import build, reference
from shader_emulation import *
from verify_hg import stats


def cheap_phase_quadrature(c, s0, s1, nodes):
    """FulumaPointPhaseQuadrature with the cheaper chord-end mapping (FulumaPointLightScattering.hlsl, Fast)."""
    s_end = np.maximum(np.minimum(s1, c.cut), s0)
    e0 = np.sqrt(c.hc2 + s0 * s0) - s0
    e1 = np.sqrt(c.hc2 + s_end * s_end) - s_end
    d0 = c.h + c.k * e0
    d1 = c.h + c.k * e1
    scale = f32(0.5) * c.h * (f32(1.0) / (d0 * d1))
    center = scale * (d0 + d1)
    half = scale * (c.k * (e0 - e1))
    xs, ws, w_center = GL_NODES[nodes]
    total = np.zeros_like(c.h)
    if w_center is not None:
        total = f32(w_center) * new_phase_sample(c, center)
    for x, w in zip(xs, ws):
        total = total + f32(w) * (new_phase_sample(c, center + f32(x) * half) + new_phase_sample(c, center - f32(x) * half))
    return total * (half * c.sample_scale)


def cheap_scattering(fr, g, unity, nodes=2):
    c = NewConstants(fr, g, unity)
    s0 = fr.near - fr.t_closest
    s1 = fr.far - fr.t_closest
    integral = new_iso_integral(fr, c, s0, s1, fr.far - fr.near)
    integral = c.p_min * integral + cheap_phase_quadrature(c, s0, s1, nodes)
    return integral * c.piece_scale


def candidates(fr, g, unity):
    return {"now 3 (old Fast)": current_scattering(fr, g, unity, 3),
            "new 3 (Accurate)": new_hg_scattering(fr, g, unity, 3),
            "new 2 (Fast)": new_hg_scattering(fr, g, unity, 2),
            "new 2 cheap": cheap_scattering(fr, g, unity, 2)}


def summary(gs, n=3000, light_range=7.3):
    print(f"range {light_range:g}")
    print(f"{'g':>5} {'method':<18}{'mean of means %':>16}{'worst p99 %':>13}{'worst max %':>13}"
          f"{'core mean %':>13}{'core max %':>12}{'cheap vs 2, max %':>19}")
    for g in gs:
        acc = {}
        worst_pair = 0.0
        for unity in (False, True):
            for point_lamp in (False, True):
                for scene in SCENES:
                    rng = np.random.default_rng(11)
                    fr, ref_in = build(scene, n, rng, light_range, point_lamp)
                    ref = reference(ref_in, g, unity, point_lamp)
                    h = np.sqrt(ref_in["h2"])
                    core = h < 0.02
                    cands = candidates(fr, g, unity)
                    valid = ref_in["valid"] & (ref > 0.01 * np.max(np.where(ref_in["valid"], ref, 0)))
                    a2 = cands["new 2 (Fast)"].astype(np.float64)
                    b2 = cands["new 2 cheap"].astype(np.float64)
                    if valid.any():
                        worst_pair = max(worst_pair, float(np.max(np.abs(b2[valid] / a2[valid] - 1)) * 100))
                    for k, v in cands.items():
                        a = acc.setdefault(k, dict(means=[], p99=[], mx=[], cmean=[], cmax=[]))
                        s = stats(v, ref, ref_in["valid"], ~core)
                        if s is not None:
                            a["means"].append(s[0]); a["p99"].append(s[1]); a["mx"].append(s[2])
                        s = stats(v, ref, ref_in["valid"], core)
                        if s is not None and scene.startswith("lamp"):
                            a["cmean"].append(s[0]); a["cmax"].append(s[2])
        for k, a in acc.items():
            pair = f"{worst_pair:>19.4f}" if k == "new 2 cheap" else ""
            print(f"{g:>5} {k:<18}{np.mean(a['means']):>16.2f}{np.max(a['p99']):>13.2f}{np.max(a['mx']):>13.2f}"
                  f"{np.mean(a['cmean']):>13.2f}{np.max(a['cmax']):>12.2f}{pair}")
        print()


if __name__ == "__main__":
    args = sys.argv[1:]
    mode = args[0] if args and args[0] in ("summary", "ranges") else "summary"
    gs = [float(a) for a in args[1:]] or [0.1, 0.2, 0.3, 0.45, 0.6, 0.8, 0.9, 0.95]
    if mode == "ranges":
        for r in (0.01, 10000.0):
            summary(gs, 1000, r)
    else:
        summary(gs)
