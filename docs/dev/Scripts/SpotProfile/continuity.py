"""Render_SpotProfile_IsContinuous in Python: worst neighbour step of estimate / reference, 128 x 128, pixels above 10% of
the brightest; light 40/60 degrees."""
import sys, os, numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from spotprof import *

CASES = [(0.7, (-3, 0, 6), (1, 0, 0), 60), (0.7, (0.6, 0.3, 7), (-0.15, -0.05, -1), 60), (0.7, (0, 0.8, 2.9), (0, -0.42, 0.9), 60),
         (0.0, (0.3, 0.2, 3), (-0.1, -0.05, -1), 60), (0.9, (-3, 0, 6), (1, 0, 0), 30)]
NAMES = ['trapezoid 6T+5A (now)', 'simpson 6T+9A (now)', 'GL3 tilt (mid fetch) 6T', 'GL3 proxy 4T', 'GL3 proxy + tilt 6T',
         'GL2 ratio, window*phase 4T', 'GL3 quadrature (Model only) 2T', 'GL3 tilt (moment channel) 4T*']
size = 128
curves = [float(a) for a in sys.argv[1:]] or [2.0]
for p in curves:
    P = power(p)
    print(f'curve x^{p}: worst neighbour step % per case (limit 3)')
    rows = {n: [] for n in NAMES}
    for g, L, D, fov in CASES:
        dirs, shape = rays_for(size, fov)
        R = setup(L, D, dirs, 40, 60, g)
        ref = reference(R, P)
        C = Ctx(R, P, np.float32)
        for n in NAMES:
            ratio = np.full(size * size, np.nan)
            est = ESTIMATORS[n](C).astype(float)
            ok = ref > 0.1 * (ref * glow_scale(R)).max() / glow_scale(R)
            thr = 0.1 * (ref * glow_scale(R)).max()
            ok = ref * glow_scale(R) > thr
            idx = np.flatnonzero(R.mask)[ok]
            ratio[idx] = est[ok] / ref[ok]
            r = ratio.reshape(size, size)
            dx = np.abs(r[:, 1:] - r[:, :-1]); dy = np.abs(r[1:, :] - r[:-1, :])
            rows[n].append(100 * max(np.nanmax(dx), np.nanmax(dy)))
    for n in NAMES:
        print(f'  {n:34s}' + ''.join(f'{v:7.2f}' for v in rows[n]))
