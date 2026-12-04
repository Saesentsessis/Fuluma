"""Point light closed-form study: the model, a float64 brute-force reference and the test rays.

Model (range r, everything below in range units unless a function says world units):
    glow = scale * integral over [s0, s1] of window(d)^2 * phase(-s / d) / (H^2 + s^2) ds
    d^2 = h^2 + s^2 (s: offset along the ray from its closest point to the lamp, h: the line's distance from the lamp)
    H^2 = h^2 + e^2 (lamp size e = 0.02), or for a point lamp H = max(h, 1e-4)
    window^2 = (1 - d^2)^2 (range scaled) or (1 - d^4)^2 (Unity's falloff)
    phase = 1 or Henyey-Greenstein relative to isotropic, (1 - g^2) / (1 + g^2 + 2 g s / d)^1.5
The functions return the integral without the light's scale (range / (4 pi) or 1), i.e. (1 / H) * integral dphi.
"""
import numpy as np

SOURCE_RADIUS = 0.02
POINT_LAMP_MIN_H = 1.0e-4
G_VALUES = (0.0, 0.3, 0.6, 0.8, 0.9, 0.95)


def padded_h2(h2, point_lamp):
    """H^2 as the shader pads it: max(h^2 + padding, min^2), padding = e^2 or 0."""
    padding = 0.0 if point_lamp else SOURCE_RADIUS ** 2
    return np.maximum(h2 + padding, POINT_LAMP_MIN_H ** 2)


def window2(d2, unity):
    x = np.minimum(d2, 1.0)
    w = (1.0 - x) * (1.0 + x) if unity else (1.0 - x)
    return w * w


def phase(s, d2, g):
    if g == 0.0:
        return np.ones_like(d2)
    c = -s / np.sqrt(np.maximum(d2, 1e-300))
    return (1.0 - g * g) / (1.0 + g * g - 2.0 * g * c) ** 1.5


def integrand(s, h2, H2, g, unity):
    d2 = h2 + s * s
    return window2(d2, unity) * phase(s, d2, g) / (H2 + s * s)


_GL_X, _GL_W = np.polynomial.legendre.leggauss(8)


def _half(lo, hi, sign, h2, H2, g, unity, panels):
    """Integral over sign * [lo, hi] (0 <= lo <= hi), composite Gauss-Legendre on panels uniform in asinh(|s| / sigma):
    logarithmic towards s = 0 so that the lamp size, the phase's step at the closest point (width ~h) and the sphere's
    edge are all resolved, whatever h."""
    sigma = np.maximum(np.minimum(np.sqrt(h2), np.sqrt(H2)) * 0.05, 1e-9)
    x0 = np.arcsinh(lo / sigma)
    x1 = np.arcsinh(hi / sigma)
    total = np.zeros_like(h2)
    step = (x1 - x0) / panels
    for k in range(panels):
        a = x0 + step * k
        for x, w in zip(_GL_X, _GL_W):
            xi = a + step * (0.5 + 0.5 * x)
            s = sigma * np.sinh(xi)
            ds = sigma * np.cosh(xi)
            total += w * integrand(sign * s, h2, H2, g, unity) * ds
    return total * step * 0.5


def brute_force(h2, s0, s1, g=0.0, unity=False, point_lamp=False, panels=160):
    """Float64 reference of the integral over [s0, s1] (arrays, range units)."""
    h2 = np.asarray(h2, np.float64)
    s0 = np.asarray(s0, np.float64)
    s1 = np.asarray(s1, np.float64)
    H2 = padded_h2(h2, point_lamp)
    neg_lo = np.clip(-s1, 0.0, None)     # the part with s <= 0, as |s| in [neg_lo, neg_hi]
    neg_hi = np.clip(-s0, 0.0, None)
    pos_lo = np.clip(s0, 0.0, None)
    pos_hi = np.clip(s1, 0.0, None)
    return (_half(neg_lo, neg_hi, -1.0, h2, H2, g, unity, panels)
            + _half(pos_lo, pos_hi, 1.0, h2, H2, g, unity, panels))


# ----------------------------------------------------------------------------------------------------------------------
# Test rays. A ray: camera at distance D from the lamp, line passing at distance h, looking towards (tc > 0) or away
# from (tc < 0) the closest point; the chord is clipped at the camera (t = 0) and optionally by the scene depth.

def make_rays(name, n, rng):
    """Returns dict(h, tc, near, far) in range units (t along the ray from the camera)."""
    def chord(h, tc, cut):
        c = np.sqrt(np.maximum(1.0 - h * h, 0.0))
        near = np.maximum(tc - c, 0.0)
        far = tc + c
        if cut is not None:
            far = near + (far - near) * cut
        keep = far > near + 1e-7
        return dict(h=h[keep], tc=tc[keep], near=near[keep], far=far[keep])

    def impact(n, D):
        # aim at random points of the unit ball: uniform over the sphere's projected volume, like the model study
        p = rng.normal(size=(n, 3))
        p /= np.linalg.norm(p, axis=1, keepdims=True)
        p *= rng.uniform(0, 1, size=(n, 1)) ** (1 / 3)
        cam = np.array([0.0, 0.0, -D])
        d = p - cam
        d /= np.linalg.norm(d, axis=1, keepdims=True)
        tc = -(d @ cam)
        closest = cam + tc[:, None] * d
        return np.linalg.norm(closest, axis=1), tc

    if name == "far":           # camera 4 ranges away, whole chords
        h, tc = impact(n, 4.0)
        return chord(h, tc, None)
    if name == "near":          # just outside the sphere
        h, tc = impact(n, 1.2)
        return chord(h, tc, None)
    if name == "inside":        # camera inside, half a range from the lamp, every direction
        h, tc = impact(n, 0.5)
        return chord(h, tc, None)
    if name == "inside_close":  # camera 0.05 range from the lamp
        h, tc = impact(n, 0.05)
        return chord(h, tc, None)
    if name == "depth":         # far camera, scene depth cutting each chord at a random point
        h, tc = impact(n, 4.0)
        return chord(h, tc, rng.uniform(0.02, 1.0, size=n))
    if name == "depth_inside":
        h, tc = impact(n, 0.5)
        return chord(h, tc, rng.uniform(0.02, 1.0, size=n))
    if name == "lamp":          # rays passing near the lamp: h log-uniform in [1e-6, 0.1], camera 3 away
        h = 10.0 ** rng.uniform(-6, -1, size=n)
        tc = np.sqrt(9.0 - h * h)
        return chord(h, tc, None)
    if name == "lamp_depth":    # the same, cut by the scene
        h = 10.0 ** rng.uniform(-6, -1, size=n)
        tc = np.sqrt(9.0 - h * h)
        return chord(h, tc, rng.uniform(0.02, 1.0, size=n))
    if name == "grazing":       # rays close to the sphere's edge
        h = 1.0 - 10.0 ** rng.uniform(-4, -1, size=n)
        tc = np.sqrt(9.0 - h * h)
        return chord(h, tc, None)
    if name == "pieces":        # short pieces anywhere on the chord (clip boxes)
        h, tc = impact(n, 4.0)
        c = np.sqrt(np.maximum(1.0 - h * h, 0.0))
        a = rng.uniform(-1, 1, size=n) * c
        length = 10.0 ** rng.uniform(-3, 0, size=n) * c
        near = tc + a
        far = np.minimum(tc + a + length, tc + c)
        keep = far > near + 1e-7
        return dict(h=h[keep], tc=tc[keep], near=near[keep], far=far[keep])
    raise ValueError(name)


SCENES = ("far", "near", "inside", "inside_close", "depth", "depth_inside", "lamp", "lamp_depth", "grazing", "pieces")


def error_stats(value, ref, floor=0.01):
    """Relative error over the rays worth at least `floor` of the scene's largest value: (max, mean, p99) in percent,
    plus the largest absolute error over all rays as a fraction of the scene's largest value."""
    mask = ref > floor * ref.max()
    rel = np.abs(value[mask] / ref[mask] - 1.0)
    peak = np.abs(value - ref).max() / ref.max()
    return rel.max() * 100, rel.mean() * 100, np.percentile(rel, 99) * 100, peak * 100
