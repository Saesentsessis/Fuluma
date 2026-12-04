"""Reference + estimators for the profiled spot light (Fuluma). float64 reference; estimators run in a chosen dtype.
The chord table is modelled as exact (float64 numeric integral of window^2 * phase over phi), cast to the dtype."""
import numpy as np

RANGE = 8.0
SRC = 0.02

def gl(n):
    x, w = np.polynomial.legendre.leggauss(n)
    return x, w

# ---------------------------------------------------------------- scene
def rays_for(size, fov_deg=60.0, step=1, start=0):
    t = np.tan(np.radians(fov_deg) / 2)
    idx = np.arange(start, size, step)
    px, py = np.meshgrid(idx, idx)
    d = np.stack([(2 * (px + 0.5) / size - 1) * t, (2 * (py + 0.5) / size - 1) * t, np.ones_like(px, float)], -1)
    d /= np.linalg.norm(d, axis=-1, keepdims=True)
    return d.reshape(-1, 3), px.shape

def cone_interval(a, b, h2, c):
    qa = b * b - c * c; qb = 2 * a * b; qc = a * a - c * c * h2
    disc = qb * qb - 4 * qa * qc
    ok = disc > 0
    sq = np.sqrt(np.where(ok, disc, 0))
    qa_s = np.where(np.abs(qa) < 1e-14, 1e-14, qa)
    r1 = (-qb - sq) / (2 * qa_s); r2 = (-qb + sq) / (2 * qa_s)
    lo_r = np.minimum(r1, r2); hi_r = np.maximum(r1, r2)
    inner = qa < 0
    mid = 0.5 * (lo_r + hi_r)
    lo = np.where(inner, lo_r, np.where(b > 0, hi_r, -np.inf))
    hi = np.where(inner, hi_r, np.where(b > 0, np.inf, lo_r))
    valid = ok & np.where(inner, a + mid * b > 0, True)
    return lo, hi, valid

class Rays:
    pass

def setup(light_pos, light_dir, dirs, inner_deg, outer_deg, g, rng=RANGE):
    L = np.asarray(light_pos, float); A = np.asarray(light_dir, float); A = A / np.linalg.norm(A)
    o = -L  # camera at origin
    tc = -(dirs @ o)
    closest = o[None, :] + dirs * tc[:, None]
    h2 = np.sum(closest * closest, -1)
    a = closest @ A; b = dirs @ A
    cO = np.cos(np.radians(outer_deg / 2)); cI = np.cos(np.radians(inner_deg / 2))
    k = 1.0 / (cI - cO)
    inside = h2 < rng * rng * (1 - 1e-9)
    S = np.sqrt(np.where(inside, rng * rng - h2, 0))
    lo, hi, v = cone_interval(a, b, h2, cO)
    near = np.maximum(np.maximum(lo, -S), -tc); far = np.minimum(hi, S)
    valid = v & inside & (far > near + 1e-9)
    li, hi_i, vi = cone_interval(a, b, h2, cI)
    iN = np.clip(li, near, far); iF = np.clip(hi_i, near, far)
    hit = vi & (iF > iN)
    R = Rays()
    m = valid
    R.mask = m
    R.h2 = h2[m]; R.a = a[m]; R.b = b[m]; R.near = near[m]; R.far = far[m]; R.iN = iN[m]; R.iF = iF[m]; R.hit = hit[m]
    R.H = np.sqrt(R.h2 + (SRC * rng) ** 2); R.k = k; R.bias = cO * k; R.g = g; R.rng = rng
    # shader's peak
    sPeak = np.where(R.a > 1e-6 * np.sqrt(R.h2 + 1e-12), R.b * R.h2 / np.where(R.a > 0, R.a, 1), np.where(R.b >= 0, R.far, R.near))
    R.peak = np.clip(sPeak, R.near, R.far)
    R.A = np.where(R.hit, R.iN, R.peak); R.B = np.where(R.hit, R.iF, R.peak)
    return R

# ---------------------------------------------------------------- model
def weight(R, s):
    """window^2 * phase at offset s (the chord table's integrand per dphi)."""
    d2 = R.h2 + s * s
    w = np.clip(1 - d2 / (R.rng * R.rng), 0, 1)
    v = w * w
    if getattr(R, 'radial', None) is not None:   # a Curve profile's radial weight in place of the window
        v = R.radial(np.sqrt(np.minimum(d2 / (R.rng * R.rng), 1.0))) * (d2 < R.rng * R.rng)
    if R.g > 0:
        v = v * phase(R, s)
    return v

def phase(R, s):
    g = R.g
    c = -s / np.sqrt(np.maximum(R.h2 + s * s, 1e-12))
    den = 1 + g * g - 2 * g * c
    return (1 - g * g) / (den * np.sqrt(den))

def xarg(R, s):
    return (R.a + s * R.b) / np.sqrt(np.maximum(R.h2 + s * s, 1e-12)) * R.k - R.bias

def _phi_quad(R, s0, s1, f, panels, order):
    """Composite GL in phi of f(s) between s0 and s1 (float64)."""
    p0 = np.arctan(s0 / R.H); p1 = np.arctan(s1 / R.H)
    x, w = gl(order)
    tot = np.zeros_like(s0)
    dp = (p1 - p0) / panels
    for i in range(panels):
        c = p0 + (i + 0.5) * dp
        for xi, wi in zip(x, w):
            ph = c + 0.5 * dp * xi
            tot += wi * f(R.H * np.tan(ph), ph)
    return tot * 0.5 * dp

def W(R, s0, s1):
    return _phi_quad(R, s0, s1, lambda s, ph: weight(R, s), 8, 8)

def M1(R, s0, s1):
    """first moment in phi of the table integrand."""
    return _phi_quad(R, s0, s1, lambda s, ph: ph * weight(R, s), 8, 8)

def reference(R, P):
    f = lambda s, ph: weight(R, s) * P(xarg(R, s))
    return _phi_quad(R, R.near, R.A, f, 64, 8) + W(R, R.A, R.B) * R.hit + _phi_quad(R, R.B, R.far, f, 64, 8)

def glow_scale(R, intensity=1.0):
    return intensity * R.rng / (4 * np.pi) / R.H

# ---------------------------------------------------------------- estimator helpers (dtype-generic)
class Ctx:
    """Per-ray values in the estimator's dtype; the table = exact W cast to dtype."""
    def __init__(self, R, P, dtype=np.float32):
        self.R64 = R; self.P = P; self.dt = dtype
        c = lambda v: np.asarray(v, dtype)
        self.h2 = c(R.h2); self.a = c(R.a); self.b = c(R.b); self.H = c(R.H)
        self.k = dtype(R.k); self.bias = dtype(R.bias); self.g = R.g
        self.near = c(R.near); self.far = c(R.far); self.A = c(R.A); self.B = c(R.B); self.hit = R.hit
        self.invr2 = dtype(1 / (R.rng * R.rng))
        self.fetches_T = 0
    def tab(self, s0, s1):
        return np.asarray(W(self.R64, s0.astype(float), s1.astype(float)), self.dt)
    def mom(self, s0, s1):
        return np.asarray(M1(self.R64, s0.astype(float), s1.astype(float)), self.dt)
    def x(self, s):
        return (self.a + s * self.b) / np.sqrt(np.maximum(self.h2 + s * s, self.dt(1e-12))) * self.k - self.bias
    def Px(self, s):
        return np.asarray(self.P(self.x(s)), self.dt)
    def ph(self, s):
        g = self.dt(self.g)
        c = -s / np.sqrt(np.maximum(self.h2 + s * s, self.dt(1e-12)))
        den = 1 + g * g - 2 * g * c
        return (1 - g * g) / (den * np.sqrt(den))
    def win(self, s):
        w = np.clip(1 - (self.h2 + s * s) * self.invr2, 0, 1)
        prox = getattr(self.R64, 'proxy', None)
        if prox is not None:      # per-profile radial proxy: a polynomial in rho = d / range (ALU)
            rho = np.sqrt(np.minimum((self.h2 + s * s) * self.invr2, 1))
            return np.asarray(np.clip(np.polyval(prox, rho.astype(float)), 0, None), self.dt)
        return w * w
    def mid(self, s0, s1):
        u0 = s0 / self.H; u1 = s1 / self.H
        c0 = 1 / np.sqrt(1 + u0 * u0); c1 = 1 / np.sqrt(1 + u1 * u1)
        return self.H * (u0 * c0 + u1 * c1) / (c0 + c1)
    def nodes(self, s0, s1, xis):
        """s at the GL nodes in phi; also the half width in phi."""
        u0 = s0 / self.H; u1 = s1 / self.H
        half = self.dt(0.5) * np.arctan2(u1 - u0, 1 + u0 * u1)
        c0 = 1 / np.sqrt(1 + u0 * u0); c1 = 1 / np.sqrt(1 + u1 * u1)
        tcn = (u0 * c0 + u1 * c1) / (c0 + c1)
        out = []
        for xi in xis:
            td = np.tan(self.dt(xi) * half)
            out.append(self.H * (tcn + td) / (1 - tcn * td))
        return out, half

# ---------------------------------------------------------------- estimators
def est_trapezoid(C, simpson=False):
    def pen(s0, s1, f0, f1):
        sm = C.mid(s0, s1); fm = C.Px(sm)
        d0 = C.tab(s0, sm); d1 = C.tab(sm, s1)
        if simpson:
            q0 = C.mid(s0, sm); q1 = C.mid(sm, s1)
            return (d0 * (f0 + 4 * C.Px(q0) + fm) + d1 * (fm + 4 * C.Px(q1) + f1)) / 6
        return 0.5 * (d0 * (f0 + fm) + d1 * (fm + f1))
    fin = C.Px(C.A)  # P(1) for hits (x = 1 at the inner cone), P(xPeak) otherwise
    fin = np.where(C.hit, C.dt(C.P(np.array(1.0))), fin)
    return pen(C.near, C.A, C.Px(C.near), fin) + C.tab(C.A, C.B) * C.hit + pen(C.B, C.far, fin, C.Px(C.far))

def _part_ratio(C, s0, s1, n, wmode):
    xi, wi = gl(n)
    ss, half = C.nodes(s0, s1, xi)
    num = 0; den = 0
    for s, w in zip(ss, wi):
        wt = C.dt(w)
        if wmode in ('phase', 'full') and C.g > 0:
            wt = wt * C.ph(s)
        if wmode == 'full':
            wt = wt * C.win(s)
        num = num + wt * C.Px(s); den = den + wt
    return num, den, half

def est_gl_ratio(C, n=3, wmode='none', split_inner=True):
    """Per penumbra part: table difference x weighted GL mean of P (P in ALU or texture). 4 table fetches (3 on misses)."""
    if split_inner:
        A, B = C.A, C.B
        inner = C.tab(A, B) * C.hit
    else:
        pk = np.asarray(C.R64.peak, C.dt); A = B = pk; inner = 0
    n0, d0, _ = _part_ratio(C, C.near, A, n, wmode)
    n1, d1, _ = _part_ratio(C, B, C.far, n, wmode)
    tiny = C.dt(1e-30)
    return C.tab(C.near, A) * n0 / np.maximum(d0, tiny) + inner + C.tab(B, C.far) * n1 / np.maximum(d1, tiny)

def est_quadrature(C, n=3):
    """Model profiles only: GL of the true integrand in the penumbra (no table there), inner part from the table."""
    def part(s0, s1):
        num, den, half = _part_ratio(C, s0, s1, n, 'full')
        return num * half
    return part(C.near, C.A) + C.tab(C.A, C.B) * C.hit + part(C.B, C.far)

def est_tilt(C, n=3, moment=False, wmode='none'):
    """Linear weight across each part from a middle table fetch (6 fetches) or a first-moment channel (4 fetches)."""
    xi, wi = gl(n)
    def part(s0, s1):
        ss, half = C.nodes(s0, s1, xi)
        dW = C.tab(s0, s1)
        if moment:
            R = C.R64
            p0 = np.arctan(s0.astype(float) / R.H); p1 = np.arctan(s1.astype(float) / R.H)
            m1 = C.mom(s0, s1).astype(float)
            cen = m1 / np.maximum(dW.astype(float), 1e-30) - 0.5 * (p0 + p1)   # centroid offset from the middle
            slope = np.asarray(3 * cen / np.maximum(half.astype(float), 1e-12), C.dt)  # relative tilt at the end: c1*half/c0
        else:
            sm = C.mid(s0, s1)
            dl = C.tab(s0, sm); dr = C.tab(sm, s1)
            slope = 2 * (dr - dl) / np.maximum(dl + dr, C.dt(1e-30))
        slope = np.clip(slope, -1, 1)
        num = 0; den = 0
        for s, x_, w in zip(ss, xi, wi):
            wt = C.dt(w) * (1 + slope * C.dt(x_))
            num = num + wt * C.Px(s); den = den + wt
        return dW * num / np.maximum(den, C.dt(1e-30))
    return part(C.near, C.A) + C.tab(C.A, C.B) * C.hit + part(C.B, C.far)

def est_proxy_tilt(C, n=3, tilt=True, use_phase=True):
    """GL in phi of P with the weight proxy window_model^2 * phase (ALU), normalised by the table difference; with tilt,
    a middle table fetch per part corrects the proxy's balance between the part's halves (linear factor)."""
    xi, wi = gl(n)
    def part(s0, s1):
        ss, half = C.nodes(s0, s1, xi)
        ws = [C.win(s) * (C.ph(s) if (C.g > 0 and use_phase) else 1) for s in ss]
        sigma = 0
        if tilt:
            assert n == 3
            sm = C.mid(s0, s1)
            dl = C.tab(s0, sm); dr = C.tab(sm, s1)
            rho_t = (dr - dl) / np.maximum(dl + dr, C.dt(1e-30))
            c0 = ws[1]; c1 = (ws[2] - ws[0]) / C.dt(2 * 0.7745966692); c2 = (ws[0] + ws[2] - 2 * ws[1]) / C.dt(1.2)
            rho_m = (c1 * C.dt(0.5)) / np.maximum(c0 + c2 / 3, C.dt(1e-30))
            sigma = np.clip(2 * (rho_t - np.clip(rho_m, -1, 1)), -1, 1)
        num = 0; den = 0
        for s, x_, w, wp in zip(ss, xi, wi, ws):
            wt = C.dt(w) * wp * (1 + sigma * C.dt(x_))
            num = num + wt * C.Px(s); den = den + wt
        return C.tab(s0, s1) * num / np.maximum(den, C.dt(1e-30))
    return part(C.near, C.A) + C.tab(C.A, C.B) * C.hit + part(C.B, C.far)

def est_wsimpson(C, limit=0.5):
    """The trapezoid's fetches (6T, P at 5 points), but P interpolated as a quadratic of the table value W through each
    part's three samples (Simpson for unequal steps), the correction limited to +-limit of the trapezoid value."""
    def pen(s0, s1, f0, f1):
        sm = C.mid(s0, s1); fm = C.Px(sm)
        h0 = C.tab(s0, sm); h1 = C.tab(sm, s1)
        T = 0.5 * (h0 * (f0 + fm) + h1 * (fm + f1))
        tiny = C.dt(1e-30)
        dd = ((f1 - fm) / np.maximum(h1, tiny) - (fm - f0) / np.maximum(h0, tiny)) / np.maximum(h0 + h1, tiny)
        corr = (h0 ** 3 + h1 ** 3) * dd / 6
        corr = np.where((h0 > tiny) & (h1 > tiny), corr, 0)
        return T - np.clip(corr, -limit * T, limit * T)
    fin = np.where(C.hit, C.dt(C.P(np.array(1.0))), C.Px(C.A))
    return pen(C.near, C.A, C.Px(C.near), fin) + C.tab(C.A, C.B) * C.hit + pen(C.B, C.far, fin, C.Px(C.far))

def est_centroid(C, halves=False):
    """First-moment channel: each part's table difference x P at the part's centroid in phi."""
    R = C.R64
    def part(s0, s1):
        s0 = s0.astype(float); s1 = s1.astype(float)
        dW = W(R, s0, s1); m1 = M1(R, s0, s1)
        p0 = np.arctan(s0 / R.H); p1 = np.arctan(s1 / R.H)
        cen = np.where(dW > 1e-30, m1 / np.maximum(dW, 1e-30), 0.5 * (p0 + p1))
        cen = np.clip(cen, np.minimum(p0, p1), np.maximum(p0, p1))
        return np.asarray(dW, C.dt) * C.Px(np.asarray(R.H * np.tan(cen), C.dt))
    if halves:
        m0 = C.mid(C.near, C.A); m1_ = C.mid(C.B, C.far)
        return part(C.near, m0) + part(m0, C.A) + C.tab(C.A, C.B) * C.hit + part(C.B, m1_) + part(m1_, C.far)
    return part(C.near, C.A) + C.tab(C.A, C.B) * C.hit + part(C.B, C.far)

_mean_cache = {}
def profile_mean(P, x):
    """Fast's M(x) = integral over w in [0,1] of P(saturate(x (1 - w^2)))."""
    w = (np.arange(256) + 0.5) / 256
    return np.mean(P(np.clip(x[..., None] * (1 - w * w), 0, 1)), -1)

def est_fast(C):
    sm = C.mid(C.near, C.far)
    x = np.maximum(C.x(sm), 0)
    return C.tab(C.near, C.far) * np.asarray(profile_mean(C.P, x.astype(float)), C.dt)

ESTIMATORS = {
    'trapezoid 6T+5A (now)':            lambda C: est_trapezoid(C, False),
    'simpson 6T+9A (now)':              lambda C: est_trapezoid(C, True),
    'GL2 ratio, no weight 4T':          lambda C: est_gl_ratio(C, 2, 'none'),
    'GL3 ratio, no weight 4T':          lambda C: est_gl_ratio(C, 3, 'none'),
    'GL2 ratio, phase weight 4T':       lambda C: est_gl_ratio(C, 2, 'phase'),
    'GL3 ratio, phase weight 4T':       lambda C: est_gl_ratio(C, 3, 'phase'),
    'GL3 ratio, window*phase 4T':       lambda C: est_gl_ratio(C, 3, 'full'),
    'GL4 ratio, phase weight 4T':       lambda C: est_gl_ratio(C, 4, 'phase'),
    'GL3 quadrature (Model only) 2T':   lambda C: est_quadrature(C, 3),
    'GL3 tilt (mid fetch) 6T':          lambda C: est_tilt(C, 3, False),
    'GL3 tilt (moment channel) 4T*':    lambda C: est_tilt(C, 3, True),
    'centroid 1pt (moment) 4T*':        lambda C: est_centroid(C, False),
    'centroid halves (moment) 6T*':     lambda C: est_centroid(C, True),
    'peak split only GL3 phase 3T':     lambda C: est_gl_ratio(C, 3, 'phase', split_inner=False),
    'peak split only GL5 phase 3T':     lambda C: est_gl_ratio(C, 5, 'phase', split_inner=False),
    'GL2 ratio, window*phase 4T':       lambda C: est_gl_ratio(C, 2, 'full'),
    'GL2 quadrature (Model only) 2T':   lambda C: est_quadrature(C, 2),
    'GL3 proxy 4T':                     lambda C: est_proxy_tilt(C, 3, False),
    'GL3 proxy + tilt 6T':              lambda C: est_proxy_tilt(C, 3, True),
    'GL3 proxy (window only) 4T':       lambda C: est_proxy_tilt(C, 3, False, False),
    'W-Simpson 6T':                     est_wsimpson,
    'fast: mean M(x) 2T+1A (now)':      est_fast,
}

VIEWS = {  # name: (light position, direction, feature intensity)
    'side':         ((-3, 0, 6), (1, 0, 0), 4.0),
    'behind/above': ((0, 0.8, 2.9), (0, -0.42, 0.9), 4.0),
    'toward lamp':  ((0.6, 0.3, 7), (-0.15, -0.05, -1), 1.0),
    'inside axis':  ((0, 0, 4), (0, 0, -1), 1.0),
    'inside off':   ((0.3, 0.2, 3), (-0.1, -0.05, -1), 1.0),
}

def power(p):
    return lambda x: np.clip(x, 0, 1) ** p
