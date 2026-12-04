"""How many ALU coefficients the angular profile P(x) needs. Fits keep P(0) and P(1) exact (continuity at both cones)."""
import sys, os, numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

xs = 0.5 - 0.5 * np.cos(np.linspace(0, np.pi, 2001))   # dense, denser at the ends
CURVES = {
    'x^2': lambda x: x ** 2, 'x': lambda x: x, 'sqrt(x)': lambda x: np.sqrt(x), 'x^4': lambda x: x ** 4,
    'smoothstep': lambda x: x * x * (3 - 2 * x), 'x^0.25': lambda x: x ** 0.25,
    'two-step': lambda x: 0.5 * np.clip(x / 0.3, 0, 1) ** 2 + 0.5 * np.clip((x - 0.6) / 0.4, 0, 1) ** 2,
}

def fit_poly(f, n, var=lambda x: x):
    """degree n in v = var(x), P(0) and P(1) pinned; returns a callable (clamped to 0..1 like the asset)."""
    v = var(xs); c0, c1 = f(0.0), f(1.0)
    base = c0 + (c1 - c0) * v
    if n < 2:
        co = np.zeros(1)
    else:
        Aq = np.stack([v * (1 - v) * v ** k for k in range(n - 1)], 1)
        co = np.linalg.lstsq(Aq, f(xs) - base, rcond=None)[0]
    def P(x):
        x = np.clip(x, 0, 1); vv = var(x)
        return np.clip(c0 + (c1 - c0) * vv + vv * (1 - vv) * sum(c * vv ** k for k, c in enumerate(co)), 0, 1)
    return P

def fit_pieces(f, K, n=3):
    """K uniform segments, each a degree-n polynomial with its end values pinned to the curve (C0)."""
    fits = []
    for i in range(K):
        g = lambda t, i=i: f((i + t) / K)
        fits.append(fit_poly(g, n))
    def P(x):
        x = np.clip(x, 0, 1); seg = np.minimum((x * K).astype(int), K - 1); t = x * K - seg
        out = np.zeros_like(x)
        for i in range(K):
            out = np.where(seg == i, fits[i](t), out)
        return out
    return P

REPS = {
    'poly 3 (2 coef)': lambda f: fit_poly(f, 3), 'poly 4 (3)': lambda f: fit_poly(f, 4), 'poly 5 (4)': lambda f: fit_poly(f, 5),
    'poly 7 (6)': lambda f: fit_poly(f, 7), 'poly 9 (8)': lambda f: fit_poly(f, 9),
    'poly 5 in sqrt x (4)': lambda f: fit_poly(f, 5, np.sqrt), 'poly 7 in sqrt x (6)': lambda f: fit_poly(f, 7, np.sqrt),
    '2 cubics (6)': lambda f: fit_pieces(f, 2), '4 cubics (12)': lambda f: fit_pieces(f, 4), '8 cubics (24)': lambda f: fit_pieces(f, 8),
}

if __name__ == '__main__':
    xt = np.linspace(0, 1, 5001)
    print('max |P_fit - P| x100 (free coefficients beyond P(0), P(1) in brackets)')
    print(f'{"representation":22s}' + ''.join(f'{c:>11s}' for c in CURVES))
    for rn, rep in REPS.items():
        print(f'{rn:22s}' + ''.join(f'{100 * np.max(np.abs(rep(f)(xt) - f(xt))):11.2f}' for f in CURVES.values()))
    if 'glow' in sys.argv:
        import accuracy
        from spotprof import power
        for rn in ('poly 5 (4)', 'poly 7 (6)', 'poly 7 in sqrt x (6)', '4 cubics (12)'):
            print('GLOW with P =', rn, '(reference: the exact curve)')
            accuracy.run(names=['GL3 proxy 4T'], P_of=lambda p, rn=rn: REPS[rn](lambda x: np.asarray(x, float) ** p))
