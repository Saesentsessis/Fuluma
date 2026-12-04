"""Float32 emulations of the point light closed form: the current shader code (FulumaPointLightScattering.hlsl, branch
FULUMA_POINT_CLOSED_FORM) and the study's candidates, operation by operation as the HLSL is written.

Every function takes float32 arrays and returns the value of FulumaPointLightScattering (the glow before the light's
radiance and scale): (1 / H) * integral of window^2 * phase dphi over [near, far], world units.
Python scalars are weak in NumPy 2 (float32 array op float stays float32); np.float32 is used where it matters.
"""
import numpy as np

f32 = np.float32
SOURCE_RADIUS2 = f32(0.02 * 0.02)
MIN_H = f32(1.0e-4)
HALF_PI = f32(np.pi / 2)
PI = f32(np.pi)


def rsqrt(x):
    return f32(1.0) / np.sqrt(x)


def dot3(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


# ----------------------------------------------------------------------------------------------------------------------
# atan2 for y >= 0

ATAN_AS = (0.999866, -0.3302995, 0.180141, -0.085133, 0.0208351)       # Abramowitz-Stegun 4.4.49 (FXC's), |e| <= 1e-5
ATAN_4 = (0.9998660, -0.3302995, 0.1801410, -0.0851330)                # FulumaAtan2NonNegativeY (FulumaLightCommon.hlsl)


def atan2_poly(y, x, coefficients=ATAN_AS, guard=True):
    """FulumaPointAtan2NonNegativeY: odd polynomial on [0, 1] and two reflections."""
    ax = np.abs(x)
    den = np.maximum(ax, y)
    if guard:
        den = np.maximum(den, f32(1.0e-30))
    r = np.minimum(ax, y) / den
    r2 = r * r
    p = np.full_like(r, f32(coefficients[-1]))
    for c in coefficients[-2::-1]:
        p = f32(c) + r2 * p
    p = r * p
    p = np.where(y > ax, HALF_PI - p, p)
    return np.where(x < 0, PI - p, p)


# ----------------------------------------------------------------------------------------------------------------------
# The ray and what the forward pass does before the integration (shared by every version)

class Fragment:
    """rayToLight (3, n), viewVector (3, n) unnormalized, range (n) and the scene distance (n): what the fragment program
    gets, float32. Computes the ray, the chord and the early outs like FulumaPointLightGlow."""

    def __init__(self, ray_to_light, view_vector, light_range, scene_distance, point_lamp):
        o = [np.asarray(c, f32) for c in ray_to_light]
        v = [np.asarray(c, f32) for c in view_vector]
        self.range = np.asarray(light_range, f32)
        self.inverse_view_length = rsqrt(dot3(v, v))
        d = [c * self.inverse_view_length for c in v]
        self.t_closest = -dot3(o, d)
        closest = [o[i] + d[i] * self.t_closest for i in range(3)]
        self.h2 = dot3(closest, closest)
        self.range2 = self.range * self.range                    # vertex stage
        self.inverse_range2 = f32(1.0) / self.range2             # vertex stage
        self.model_x = f32(0.0) if point_lamp else SOURCE_RADIUS2
        self.padding = self.model_x * self.range2                # vertex stage (FulumaPointLampPadding)
        self.hit = self.h2 < self.range2
        half_chord = np.sqrt(np.maximum(self.range2 - self.h2, f32(0)))
        self.near = np.maximum(self.t_closest - half_chord, f32(0))
        self.far = np.minimum(self.t_closest + half_chord, np.asarray(scene_distance, f32))
        self.hit &= self.far > self.near
        self.padded_h2 = np.maximum(self.h2 + self.padding, MIN_H * MIN_H * self.range2)
        self.inverse_h = rsqrt(self.padded_h2)
        self.H = self.padded_h2 * self.inverse_h


# ----------------------------------------------------------------------------------------------------------------------
# The current shader

def current_window_integral(u0, u1, dphi, a, b, unity):
    du = u1 - u0
    if unity:
        p0 = f32(1.0) - a * a
        p1 = f32(-2.0) * a * b
        p2 = -b * b
        u0s, u1s = u0 * u0, u1 * u1
        u0c, u1c = u0s * u0, u1s * u1
        u0f, u1f = u0c * u0s, u1c * u1s
        j1 = du - dphi
        j2 = (u1c - u0c) * f32(1.0 / 3.0) - j1
        j3 = (u1f - u0f) * f32(0.2) - j2
        j4 = (u1f * u1s - u0f * u0s) * f32(1.0 / 7.0) - j3
        return (p0 * p0 * dphi + f32(2.0) * p0 * p1 * j1 + (p1 * p1 + f32(2.0) * p0 * p2) * j2
                + f32(2.0) * p1 * p2 * j3 + p2 * p2 * j4)
    A = f32(1.0) - a
    B = b
    du3 = du * (u1 * u1 + u1 * u0 + u0 * u0)
    return (A + B) * (A + B) * dphi - (f32(2.0) * A * B + B * B) * du + B * B * du3 * f32(1.0 / 3.0)


def phase_hg(cos_scatter, g):
    a, b, m = f32(1 - g * g), f32(1 + g * g), f32(2 * g)
    r = rsqrt(b - m * cos_scatter)
    return a * r * r * r


def current_window_squared(d2, inverse_range2, unity):
    u = f32(1.0 if unity else 0.0)
    w = np.clip((f32(1.0) - d2 * inverse_range2) * (f32(1.0) + d2 * (u * inverse_range2)), f32(0), f32(1))
    return w * w


def current_piece(fr, near, far, g, unity, nodes, atan=ATAN_AS):
    """FulumaPointPiece of the current shader: the integral of window^2 * phase dphi."""
    a = fr.h2 * fr.inverse_range2
    b = fr.padded_h2 * fr.inverse_range2
    u0 = (near - fr.t_closest) * fr.inverse_h
    u1 = (far - fr.t_closest) * fr.inverse_h
    dphi = atan2_poly(u1 - u0, f32(1.0) + u0 * u1, atan)
    integral = current_window_integral(u0, u1, dphi, a, b, unity)
    if g > 0:
        cos0 = rsqrt(f32(1.0) + u0 * u0)
        cos1 = rsqrt(f32(1.0) + u1 * u1)
        tan_center = (u0 * cos0 + u1 * cos1) / (cos0 + cos1)
        half_width = f32(0.5) * dphi

        def deviation(s):
            d2 = fr.h2 + s * s
            inverse_d = rsqrt(np.maximum(d2, f32(1.0e-12)))
            return current_window_squared(d2, fr.inverse_range2, unity) * (phase_hg(-s * inverse_d, g) - f32(1.0))

        def plus_minus(tan_delta):
            return ((tan_center + tan_delta) / (f32(1.0) - tan_center * tan_delta),
                    (tan_center - tan_delta) / (f32(1.0) + tan_center * tan_delta))

        if nodes == 3:
            o = plus_minus(np.tan(f32(0.7745966692) * half_width))
            total = (f32(8.0 / 9.0) * deviation(fr.H * tan_center)
                     + f32(5.0 / 9.0) * (deviation(fr.H * o[0]) + deviation(fr.H * o[1])))
        else:
            i = plus_minus(np.tan(f32(0.5384693101) * half_width))
            o = plus_minus(np.tan(f32(0.9061798459) * half_width))
            total = (f32(0.5688888889) * deviation(fr.H * tan_center)
                     + f32(0.4786286705) * (deviation(fr.H * i[0]) + deviation(fr.H * i[1]))
                     + f32(0.2369268851) * (deviation(fr.H * o[0]) + deviation(fr.H * o[1])))
        integral = integral + total * half_width
    return integral


def current_scattering(fr, g=0.0, unity=False, nodes=5, atan=ATAN_AS, near=None, far=None):
    near = fr.near if near is None else near
    far = fr.far if far is None else far
    return current_piece(fr, near, far, g, unity, nodes, atan) * fr.inverse_h


# ----------------------------------------------------------------------------------------------------------------------
# The candidate, as the HLSL of docs/dev/PointLightClosedFormStudy.md is written.
#
# Isotropic, in s (no u = s / H, no a, b). With m = H^2 + s^2 (the padded squared distance) and K1 = range^2 + padding:
#   range scaled: window^2 range^4 / m = (K1 - m)^2 / m = m - 2 K1 + K1^2 / m
#     range^4 * integral ds = K1^2 dphi / H + ds (q / 3 - M),  q = s0^2 + s0 s1 + s1^2,  M = 2 K1 - H^2 = K1 + range^2 - h^2
#   Unity (range units, x = the lamp's padding, _FulumaPointLightModel.x): window^2 / m =
#     m^3 + 2 alpha m^2 + gamma m - 2 alpha beta + beta^2 / m,  alpha = -2 x, beta = 1 - x^2, gamma = alpha^2 - 2 beta
#     integral dphi = (H / range^2) (s1 G(z1) - s0 G(z0)) + beta^2 dphi,  z = s^2 / range^2,  G = c0 + z (c1 + z (c2 + z / 7))
# dphi = atan2(ds, (H^2 + s0 s1) / H).
#
# Henyey-Greenstein: p_min * isotropic + Gauss-Legendre of window^2 (phase - p_min) in the rational variable
#   t = w / (w + k) = h / (h + k (d - s)),  w = (s + d) / h = tan(phi' / 2 + pi / 4) (phi' = atan(s / h), the true angle),
#   k = min(kappa, h / H), over [s0, min(s1, HG_CUT h)].

import os

GL_NODES = {
    2: ((0.5773502692,), (1.0,), None),
    3: ((0.7745966692,), (5.0 / 9.0,), 8.0 / 9.0),
    4: ((0.3399810436, 0.8611363116), (0.6521451549, 0.3478548451), None),
    5: ((0.5384693101, 0.9061798459), (0.4786286705, 0.2369268851), 0.5688888889),
}
HG_CUT = float(os.environ.get("FULUMA_HG_CUT", "4.0"))      # the samples stop at s = HG_CUT * h
HG_MIN_H_OVER_H = 1.0e-3      # the samples' variable takes h no smaller than this fraction of the padded H


class NewConstants:
    """FulumaMakePointConstants of the candidate."""

    def __init__(self, fr, g, unity):
        self.unity = unity
        self.g = g
        if unity:
            x = fr.model_x
            alpha = f32(-2.0) * x
            beta = f32(1.0) - x * x
            gamma = alpha * alpha - f32(2.0) * beta
            b = fr.padded_h2 * fr.inverse_range2
            self.c0 = b * (b * (b + f32(2.0) * alpha) + gamma) - f32(2.0) * alpha * beta
            self.c1 = b * (b + f32(4.0 / 3.0) * alpha) + f32(1.0 / 3.0) * gamma
            self.c2 = f32(0.6) * b + f32(0.4) * alpha
            self.angle_scale = beta * beta
            self.polynomial_scale = fr.padded_h2 * fr.inverse_h * fr.inverse_range2
            self.piece_scale = fr.inverse_h
        else:
            k1 = fr.range2 + fr.padding
            self.M = k1 + (fr.range2 - fr.h2)
            self.angle_scale = k1 * k1 * fr.inverse_h
            self.piece_scale = fr.inverse_range2 * fr.inverse_range2
        if g > 0:
            a, b_, m = f32(1 - g * g), f32(1 + g * g), f32(2 * g)       # _FulumaPhase.xyz
            self.phase_a = a
            self.phase_plus = b_ + m
            self.phase_minus = b_ - m
            self.kappa = self.phase_minus / a                           # (1 - g) / (1 + g)
            r = rsqrt(self.phase_plus)
            self.p_min = a * r * r * r                                  # (1 - g) / (1 + g)^2
            hc2 = np.maximum(fr.h2, f32(HG_MIN_H_OVER_H * HG_MIN_H_OVER_H) * fr.padded_h2)
            inverse_h = rsqrt(hc2)
            self.hc2 = hc2
            self.h = hc2 * inverse_h
            self.k = np.minimum(self.kappa, self.h * fr.inverse_h)
            self.quarter_h2 = f32(0.25) * hc2 * fr.inverse_range2
            self.padding_term = (fr.padded_h2 - hc2) * fr.inverse_range2
            self.cut = f32(HG_CUT) * self.h
            hk = f32(0.5) * self.h * self.k
            # the samples' sum, times this and the half width, in the isotropic piece's units
            self.sample_scale = hk * fr.inverse_range2 * (fr.padded_h2 * fr.inverse_h) if unity else hk * fr.range2


def new_iso_integral(fr, c, s0, s1, ds, atan=ATAN_AS):
    p = s0 * s1
    dphi = atan2_poly(ds, (fr.padded_h2 + p) * fr.inverse_h, atan, guard=False)
    if c.unity:
        z0 = s0 * s0 * fr.inverse_range2
        z1 = s1 * s1 * fr.inverse_range2
        g0 = c.c0 + z0 * (c.c1 + z0 * (c.c2 + z0 * f32(1.0 / 7.0)))
        g1 = c.c0 + z1 * (c.c1 + z1 * (c.c2 + z1 * f32(1.0 / 7.0)))
        return c.polynomial_scale * (s1 * g1 - s0 * g0) + c.angle_scale * dphi
    total = s0 + s1
    q = total * total - p
    return c.angle_scale * dphi + ds * (q * f32(1.0 / 3.0) - c.M)


def new_phase_sample(c, t):
    Q = f32(1.0) - t
    P = c.k * t
    P2 = P * P
    Q2 = Q * Q
    X = P2 + Q2
    PQ2 = P2 * Q2
    num = c.quarter_h2 * (X * X)               # d^2 / range^2 * PQ2
    den = num + c.padding_term * PQ2           # D^2 / range^2 * PQ2
    R = f32(1.0) / (PQ2 * den)
    x = (num * den) * R                        # d^2 / range^2
    w = (f32(1.0) - x) * (f32(1.0) + x) if c.unity else f32(1.0) - x
    q = X * rsqrt(X * (c.phase_plus * P2 + c.phase_minus * Q2))     # (b - m cos)^-1/2, cos = (Q2 - P2) / X
    return (w * w) * ((X * PQ2) * R) * (c.phase_a * q * q * q - c.p_min)


def new_phase_quadrature(c, s0, s1, nodes):
    s_end = np.maximum(np.minimum(s1, c.cut), s0)
    e0 = np.sqrt(c.hc2 + s0 * s0) - s0
    e1 = np.sqrt(c.hc2 + s_end * s_end) - s_end
    t0 = c.h / (c.h + c.k * e0)
    t1 = c.h / (c.h + c.k * e1)
    center = f32(0.5) * (t0 + t1)
    half = f32(0.5) * (t1 - t0)
    xs, ws, w_center = GL_NODES[nodes]
    total = np.zeros_like(c.h)
    if w_center is not None:
        total = f32(w_center) * new_phase_sample(c, center)
    for x, w in zip(xs, ws):
        total = total + f32(w) * (new_phase_sample(c, center + f32(x) * half) + new_phase_sample(c, center - f32(x) * half))
    return total * (half * c.sample_scale)


def new_piece(fr, c, near, far, nodes=4, atan=ATAN_AS):
    """FulumaPointPiece of the candidate: the piece's integral before constants.pieceScale."""
    s0 = near - fr.t_closest
    s1 = far - fr.t_closest
    integral = new_iso_integral(fr, c, s0, s1, far - near, atan)
    if c.g > 0:
        integral = c.p_min * integral + new_phase_quadrature(c, s0, s1, nodes)
    return integral


def new_scattering(fr, g=0.0, unity=False, nodes=4, atan=ATAN_AS, near=None, far=None):
    near = fr.near if near is None else near
    far = fr.far if far is None else far
    c = NewConstants(fr, g, unity)
    return new_piece(fr, c, near, far, nodes, atan) * c.piece_scale


def new_iso_scattering(fr, unity=False, atan=ATAN_AS, near=None, far=None):
    return new_scattering(fr, 0.0, unity, 4, atan, near, far)


def new_hg_scattering(fr, g, unity=False, nodes=4, atan=ATAN_AS, near=None, far=None):
    return new_scattering(fr, g, unity, nodes, atan, near, far)
