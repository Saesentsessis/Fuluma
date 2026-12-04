"""Continuity (Render_SpotProfile_IsContinuous's five cases) for the tau estimators."""
import sys, os, numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import tau
from tau import sp
CASES = [(0.7, (-3, 0, 6), (1, 0, 0), 60), (0.7, (0.6, 0.3, 7), (-0.15, -0.05, -1), 60), (0.7, (0, 0.8, 2.9), (0, -0.42, 0.9), 60),
         (0.0, (0.3, 0.2, 3), (-0.1, -0.05, -1), 60), (0.9, (-3, 0, 6), (1, 0, 0), 30)]
NAMES = [n for n in sp.ESTIMATORS if n.startswith('A unsplit')] or ['simpson 6T+9A (now)', 'tau GL3, mid fetch (6T)', 'tau GL3, integrand channel (4T)', 'tau GL2, integrand channel (4T)', 'tau GL3, channel + mid (6T)']
size = 128
for p in [float(a) for a in sys.argv[1:]] or [2.0]:
    P = sp.power(p); rows = {n: [] for n in NAMES}
    for g, L, D, fov in CASES:
        dirs, _ = sp.rays_for(size, fov)
        R = sp.setup(L, D, dirs, 40, 60, g); R.radial = None; R.proxy = None
        ref = sp.reference(R, P); glow = ref * sp.glow_scale(R); ok = glow > 0.1 * glow.max()
        C = sp.Ctx(R, P, np.float32)
        for n in NAMES:
            ratio = np.full(size * size, np.nan)
            ratio[np.flatnonzero(R.mask)[ok]] = sp.ESTIMATORS[n](C).astype(float)[ok] / ref[ok]
            r = ratio.reshape(size, size)
            rows[n].append(100 * max(np.nanmax(np.abs(r[:, 1:] - r[:, :-1])), np.nanmax(np.abs(r[1:, :] - r[:-1, :]))))
    print(f'curve x^{p}: worst neighbour step % per case (limit 3)')
    for n in NAMES:
        print(f'  {n:34s}' + ''.join(f'{v:7.2f}' for v in rows[n]))
