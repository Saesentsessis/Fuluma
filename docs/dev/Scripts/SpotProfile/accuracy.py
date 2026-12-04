import sys, os, numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from spotprof import *

def run(dtype=np.float32, size=48, step=1, start=0, names=None, curves=(2, 1, 0.5, 4), gs=(0, 0.7, 0.9), detail=False, inner=30, P_of=None, radial=None, proxy=None):
    names = names or list(ESTIMATORS)
    agg = {n: {c: [0, 0] for c in curves} for n in names}
    for p in curves:
        P = power(p)
        Pest = P_of(p) if P_of else P
        for g in gs:
            for vname, (L, D, fi) in VIEWS.items():
                dirs, _ = rays_for(size, 60, step, start)
                R = setup(L, D, dirs, inner, 60, g)
                R.radial = radial; R.proxy = proxy
                ref = reference(R, P)
                keep = ref * glow_scale(R, fi) >= 0.02
                if keep.sum() < 5: continue
                C = Ctx(R, Pest, dtype)
                for n in names:
                    e = np.abs(ESTIMATORS[n](C).astype(float)[keep] / ref[keep] - 1) * 100
                    a = agg[n][p]; a[0] = max(a[0], e.max()); a[1] = max(a[1], e.mean())
                    if detail: print(f'  p={p} g={g} {vname:13s} {n:34s} worst {e.max():6.2f} mean {e.mean():5.2f}  ({keep.sum()} px)')
    print(f'worst / mean % over 5 views x g {gs} (max of each), {size}x{size} step {step}, {dtype.__name__}')
    print(f'{"estimator":34s}' + ''.join(f'   x^{c:<10}' for c in curves))
    for n in names:
        print(f'{n:34s}' + ''.join(f'  {agg[n][c][0]:5.1f}/{agg[n][c][1]:4.1f}  ' for c in curves))

if __name__ == '__main__':
    if 'validate' in sys.argv:   # the tests' grid (every 5th pixel from 2), default curve, per view
        run(names=['trapezoid 6T+5A (now)', 'simpson 6T+9A (now)', 'fast: mean M(x) 2T+1A (now)'], curves=(2,), gs=(0, 0.7, 0.8, 0.9), step=5, start=2, detail=True)
    elif 'curves' in sys.argv:   # Curve profiles: the table holds another radial weight than the model window the ALU proxy assumes
        names = ['trapezoid 6T+5A (now)', 'simpson 6T+9A (now)', 'GL3 tilt (mid fetch) 6T', 'GL3 proxy 4T', 'GL3 proxy + tilt 6T', 'GL3 proxy (window only) 4T']
        for label, rad in [('linear 1 - rho', lambda r: 1 - r), ('flat to 0.7 then smoothstep down', lambda r: 1 - np.clip((r - 0.7) / 0.3, 0, 1) ** 2 * (3 - 2 * np.clip((r - 0.7) / 0.3, 0, 1))),
                           ('unity window (1 - rho^4)^2', lambda r: (1 - r ** 4) ** 2), ('steep (1 - rho)^4', lambda r: (1 - r) ** 4)]:
            print('RADIAL CURVE:', label)
            run(names=names, radial=rad)
            rr = np.linspace(0, 1, 257)
            for deg in (3, 5):
                print(f'  ... with a degree-{deg} polynomial in rho fitted to the curve as the proxy:')
                run(names=['GL3 proxy 4T', 'GL3 proxy + tilt 6T'], radial=rad, proxy=np.polyfit(rr, rad(rr), deg))
    elif 'tests' in sys.argv:   # the tests' own grid and cases
        names = ['trapezoid 6T+5A (now)', 'simpson 6T+9A (now)', 'W-Simpson 6T', 'GL3 tilt (mid fetch) 6T', 'GL3 proxy 4T', 'GL2 ratio, window*phase 4T', 'GL3 quadrature (Model only) 2T']
        run(names=names, step=5, start=2, gs=(0, 0.7, 0.8, 0.9))
    else:
        run()
