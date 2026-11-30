"""Point light in-scattering: integration schemes against a brute-force reference.

Model (the spot light's, without the angular falloff): along the view ray inside the light's sphere (range r = 1),
    integrand = window(d)^2 / (d^2 + e^2) * phase(cos),  window = 1 - d^2 / r^2,  e = 0.02 r (lamp size),
    phase = 1 (isotropic) or Henyey-Greenstein relative to isotropic, a / (b - m c)^1.5, c = -s / d.
With s the offset from the ray's closest point to the lamp (distance h), H^2 = h^2 + e^2 and s = H tan(phi):
    ds / (d^2 + e^2) = dphi / H,  so  I = (1 / H) * integral of window^2 * phase dphi.

Schemes (cost in samples; every sample needs one tan to place it, see the spot shader for the trig-free node trick):
    GL3 x1   one 3-point Gauss-Legendre segment over the chord (what a spot light's penumbra segment does)
    GL3 x2   the chord split at the closest point (phi = 0) when it contains it, 3 points each side
    GL5 x1   one 5-point segment (the same 5-6 samples as GL3 x2, without the split)
    exact    isotropic only: the window polynomial integrated in closed form, float32
    exact*HG the closed-form window times the phase averaged with GL3 x2 (what an accurate HG shader could do)
    fast     one sample: (dphi / H) window(mid)^2 phase(mid) (the spot light's Fast)
    fast+cw  closed-form window, one phase sample at the midpoint
    fast+sch closed-form window times Schlick's phase averaged in closed form over the chord, k from g

Scenes (rays from a camera at distance D from the lamp, aimed at random points of the sphere):
    far      D = 4: rays through the whole sphere
    near     D = 1.2: close to the light
    inside   D = 0.5: camera inside the sphere
    depth    D = 4, scene depth cutting each ray at a random point of its chord
Errors are relative to the reference, over rays whose value is at least 1% of the scene's largest.
"""
import math
import numpy as np

E = 0.02
RNG = np.random.default_rng(7)
N = 20000


def rays(distance, n=N, depth_cut=False):
    cam = np.array([0.0, 0.0, -distance])
    # aim at random points inside the unit sphere: every ray crosses it
    p = RNG.normal(size=(n, 3))
    p /= np.linalg.norm(p, axis=1, keepdims=True)
    p *= RNG.uniform(0, 1, size=(n, 1)) ** (1 / 3)
    d = p - cam
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    # closest point of the line to the lamp (origin): t_c = -cam . d
    tc = -(cam @ d.T)
    closest = cam + tc[:, None] * d
    h = np.linalg.norm(closest, axis=1)
    half = np.sqrt(np.maximum(1 - h * h, 0))
    s0 = -half
    s1 = half
    # the camera itself: the ray starts at s = -tc
    s0 = np.maximum(s0, -tc)
    if depth_cut:
        s1 = s0 + (s1 - s0) * RNG.uniform(0.05, 1, size=n)
    keep = s1 > s0 + 1e-6
    return h[keep], s0[keep], s1[keep]


def hg(c, g):
    if g == 0:
        return np.ones_like(c)
    a, b, m = 1 - g * g, 1 + g * g, 2 * g
    return a / (b - m * c) ** 1.5


def integrand(h, H, phi, g):
    s = H * np.tan(phi)
    d2 = h * h + s * s
    window = np.maximum(1 - d2, 0)
    return window * window * hg(-s / np.sqrt(np.maximum(d2, 1e-24)), g)


GL3 = (np.array([-math.sqrt(3 / 5), 0, math.sqrt(3 / 5)]), np.array([5 / 9, 8 / 9, 5 / 9]))
GL5x = np.array([-0.9061798459386640, -0.5384693101056831, 0, 0.5384693101056831, 0.9061798459386640])
GL5w = np.array([0.2369268850561891, 0.4786286704993665, 0.5688888888888889, 0.4786286704993665, 0.2369268850561891])


def gauss(h, H, p0, p1, g, nodes, weights):
    c, hw = (p0 + p1) / 2, (p1 - p0) / 2
    total = 0
    for x, w in zip(nodes, weights):
        total = total + w * integrand(h, H, c + x * hw, g)
    return total * hw / H


def reference(h, H, p0, p1, g):
    k = 400
    total = 0
    for i in range(k):
        a = p0 + (p1 - p0) * i / k
        b = p0 + (p1 - p0) * (i + 1) / k
        total = total + gauss(h, H, a, b, g, GL5x, GL5w)
    return total


def gl3_split(h, H, p0, p1, g):
    split = (p0 < 0) & (p1 > 0)
    one = gauss(h, H, p0, p1, g, *GL3)
    two = gauss(h, H, p0, np.where(split, 0, p1), g, *GL3) + gauss(h, H, np.where(split, 0, p0), p1, g, *GL3)
    return np.where(split, two, one)


def window_closed_form(h, H, s0, s1, dtype=np.float32):
    """(1 / H) integral of (A - B t^2)^2 dphi = (A + B)^2 dphi - (2AB + B^2) dt + B^2 dt^3 / 3, all float32."""
    h, H, s0, s1 = (np.asarray(v, dtype) for v in (h, H, s0, s1))
    t0, t1 = s0 / H, s1 / H
    dphi = np.arctan2(t1 - t0, dtype(1) + t0 * t1)
    A = dtype(1) - h * h
    B = H * H
    dt = t1 - t0
    dt3 = dt * (t1 * t1 + t1 * t0 + t0 * t0)
    return ((A + B) ** 2 * dphi - (2 * A * B + B * B) * dt + B * B * dt3 / dtype(3)) / H


def schlick_mean(p0, p1, g):
    """Schlick's phase (1 - k^2) / (1 + k c)^2 relative to isotropic, c = -sin(phi), averaged over [p0, p1] in closed
    form: the antiderivative of 1 / (1 - k sin phi)^2."""
    if g == 0:
        return np.ones_like(p0)
    k = 1.55 * g - 0.55 * g ** 3
    k = min(k, 0.98)
    q = math.sqrt(1 - k * k)

    def F(phi):
        # integral of dphi / (1 - k sin phi)^2 = -k cos/((1-k^2)(1 - k sin)) + 1/(1-k^2)^1.5 * 2 atan((tan(phi/2) - k)/q)
        return -k * np.cos(phi) / ((1 - k * k) * (1 - k * np.sin(phi))) + 2 / q ** 3 * np.arctan((np.tan(phi / 2) - k) / q)

    width = p1 - p0
    return (1 - k * k) * (F(p1) - F(p0)) / np.maximum(width, 1e-12)


def schemes(h, s0, s1, g):
    H = np.sqrt(h * h + E * E)
    p0, p1 = np.arctan(s0 / H), np.arctan(s1 / H)
    out = {
        "GL3 x1": gauss(h, H, p0, p1, g, *GL3),
        "GL3 x2": gl3_split(h, H, p0, p1, g),
        "GL5 x1": gauss(h, H, p0, p1, g, GL5x, GL5w),
    }
    cw = window_closed_form(h, H, s0, s1).astype(np.float64)
    if g == 0:
        out["exact"] = cw
    else:
        # phase mean by GL3 x2 on the phase alone, times the exact window integral
        def phase_only(phi):
            s = H * np.tan(phi)
            return hg(-s / np.sqrt(h * h + s * s), g)
        split = (p0 < 0) & (p1 > 0)
        def mean3(a, b):
            c, hw = (a + b) / 2, (b - a) / 2
            return sum(w * phase_only(c + x * hw) for x, w in zip(*GL3)) / 2
        w0 = np.where(split, -p0, 0)
        w1 = np.where(split, p1, p1 - p0)
        mean = np.where(split, (mean3(p0, np.zeros_like(p0)) * w0 + mean3(np.zeros_like(p1), p1) * w1) / (p1 - p0),
                        mean3(p0, p1))
        out["exact*HG"] = cw * mean
    if g > 0:
        # control variate: the exact isotropic value plus the samples' estimate of the phase's deviation from 1
        def deviation(nodes, weights, a, b):
            c, hw = (a + b) / 2, (b - a) / 2
            total = 0
            for x, w in zip(nodes, weights):
                phi = c + x * hw
                s = H * np.tan(phi)
                d2 = h * h + s * s
                window = np.maximum(1 - d2, 0)
                total = total + w * window * window * (hg(-s / np.sqrt(d2), g) - 1)
            return total * hw / H
        split = (p0 < 0) & (p1 > 0)
        out["cv GL3 x1"] = cw + deviation(*GL3, p0, p1)
        out["cv GL3 x2"] = cw + np.where(split, deviation(*GL3, p0, np.zeros_like(p0)) + deviation(*GL3, np.zeros_like(p1), p1),
                                         deviation(*GL3, p0, p1))
        out["cv GL5 x1"] = cw + deviation(GL5x, GL5w, p0, p1)
    mid = (p0 + p1) / 2
    sm = H * np.tan(mid)
    dm2 = h * h + sm * sm
    phase_mid = hg(-sm / np.sqrt(dm2), g)
    out["fast"] = (p1 - p0) / H * np.maximum(1 - dm2, 0) ** 2 * phase_mid
    out["fast+cw"] = cw * phase_mid
    if g > 0:
        out["fast+sch"] = cw * schlick_mean(p0, p1, g)
    return out


def report():
    scenes = {"far": dict(distance=4), "near": dict(distance=1.2), "inside": dict(distance=0.5),
              "depth": dict(distance=4, depth_cut=True)}
    for g in (0.0, 0.3, 0.6, 0.8, 0.9):
        print(f"\n=== g = {g} ===")
        header = None
        for name, kw in scenes.items():
            h, s0, s1 = rays(**kw)
            H = np.sqrt(h * h + E * E)
            ref = reference(h, H, np.arctan(s0 / H), np.arctan(s1 / H), g)
            res = schemes(h, s0, s1, g)
            mask = ref > 0.01 * ref.max()
            if header is None:
                header = list(res)
                print(f"{'scene':<8}" + "".join(f"{k:>18}" for k in header))
            row = f"{name:<8}"
            for k in header:
                err = np.abs(res[k][mask] / ref[mask] - 1)
                row += f"{np.mean(err) * 100:>9.2f}/{np.percentile(err, 99) * 100:>7.2f}%"
            print(row)
    print("\ncells: mean / 99th-percentile relative error")


if __name__ == "__main__":
    report()
