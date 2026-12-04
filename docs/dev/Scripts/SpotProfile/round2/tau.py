"""Round 2: the penumbra in the cone-local variable tau.
Along a ray the falloff argument is x(phi) = k (C cos(phi - phi0) - cosOuter), C = sqrt((a/h)^2 + b^2). With
xp = k C - bias (x at the peak) and tau = sqrt(xp - x) (= sqrt(2 k C) sin(|phi - phi0| / 2)), P's argument is xp - tau^2:
a part of the penumbra is integral q(tau) P(xp - tau^2) dtau, q the chord table's integrand in tau measure (smooth).
q is modelled per part as a low-order polynomial pinned by table data; P is integrated by GL in tau (exact for x^2)."""
import sys, os, numpy as np
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import spotprof as sp, accuracy

def geometry(C):
    dt = C.dt
    Cc = np.sqrt(C.a * C.a / np.maximum(C.h2, dt(1e-12)) + C.b * C.b)
    alpha = C.k * Cc
    return alpha - C.bias, alpha       # xp, alpha

def est_tau(C, n=3, mode='chan', exactP=False, pad_fix=True):
    dt = C.dt; R = C.R64
    xp, alpha = geometry(C)
    xi, wi = sp.gl(64 if exactP else n)
    def tau_of(s):
        return np.sqrt(np.maximum(xp - C.x(s), 0))
    def part(s0, s1, x0=None, x1=None):
        t0 = tau_of(s0); t1 = tau_of(s1)
        eta = (t1 - t0) * dt(0.5); tm = (t0 + t1) * dt(0.5)
        aeta = np.abs(eta)
        dW = C.tab(s0, s1)
        if mode == 'mid':
            sm = C.mid(s0, s1)
            tmid = tau_of(sm)
            ts = np.clip((tmid - tm) / np.where(aeta > 1e-12, eta, 1), -0.9, 0.9)
            r = C.tab(s0, sm) / np.maximum(dW, dt(1e-30))
            sigma = np.clip(((ts + 1) - 2 * r) * 2 / (1 - ts * ts), -1, 1)
            q = [1 + sigma * dt(x_) for x_ in xi]
            norm = dW * dt(0.5)
        else:
            def wend(s, t):       # the table's integrand channel at the end, in tau measure
                w = np.asarray(sp.weight(R, s.astype(float)), dt)
                jac = np.sqrt(2 / alpha) / np.sqrt(np.maximum(1 - t * t / (2 * alpha), dt(1e-6)))
                if pad_fix:       # d phi_padded / d phi_true
                    jac = jac * (C.H * (C.h2 + s * s)) / (np.sqrt(np.maximum(C.h2, dt(1e-12))) * (C.H * C.H + s * s))
                return w * jac
            w0 = wend(s0, t0); w1 = wend(s1, t1)
            mean = dW / np.maximum(aeta, dt(1e-20))
            if mode == 'chan':        # quadratic through both ends with the table's integral
                c = dt(0.75) * (mean - (w0 + w1))
                c = np.clip(c, -dt(0.5) * np.minimum(w0, w1) - dt(0.25) * np.abs(w1 - w0), 3 * mean)
                q = [np.maximum((w0 + w1) * dt(0.5) + (w1 - w0) * dt(0.5 * x_) + c * dt(1 - x_ * x_), 0) for x_ in xi]
                norm = aeta
            elif mode == 'cubic':     # ends + the two halves' integrals (a middle fetch, or a first-moment channel)
                sm = C.mid(s0, s1)
                ts = np.clip((tau_of(sm) - tm) / np.where(aeta > 1e-12, eta, 1), -0.9, 0.9)
                left = C.tab(s0, sm) / np.maximum(aeta, dt(1e-20))
                lin_tot = w0 + w1
                lin_left = (w0 + w1) * dt(0.5) * (ts + 1) + (w1 - w0) * dt(0.25) * (ts * ts - 1)
                c = dt(0.75) * (mean - lin_tot)
                d = (left - lin_left - c * (ts - ts ** 3 / 3 + dt(2 / 3))) / (ts * ts / 2 - ts ** 4 / 4 - dt(0.25))
                q = [np.maximum((w0 + w1) * dt(0.5) + (w1 - w0) * dt(0.5 * x_) + (c + d * dt(x_)) * dt(1 - x_ * x_), 0) for x_ in xi]
                norm = aeta
            else:                     # 'ends': linear shape from the ends, scaled to the table's integral
                sigma = np.clip((w1 - w0) / np.maximum(w0 + w1, dt(1e-30)), -1, 1)
                q = [1 + sigma * dt(x_) for x_ in xi]
                norm = dW * dt(0.5)
        tot = 0
        for x_, w_, q_ in zip(xi, wi, q):
            t = tm + eta * dt(x_)
            tot = tot + dt(w_) * q_ * np.asarray(C.P(xp - t * t), dt)
        out = norm * tot
        return np.where(aeta > 1e-7, out, dW * np.asarray(C.P(xp - tm * tm), dt))
    return part(C.near, C.A) + C.tab(C.A, C.B) * C.hit + part(C.B, C.far)

sp.ESTIMATORS.update({
    'tau GL3, mid fetch (6T)':           lambda C: est_tau(C, 3, 'mid'),
    'tau GL2, mid fetch (6T)':           lambda C: est_tau(C, 2, 'mid'),
    'tau GL3, integrand channel (4T)':   lambda C: est_tau(C, 3, 'chan'),
    'tau GL2, integrand channel (4T)':   lambda C: est_tau(C, 2, 'chan'),
    'tau GL3, chan, no pad fix (4T)':    lambda C: est_tau(C, 3, 'chan', pad_fix=False),
    'tau GL3, linear from ends (4T)':    lambda C: est_tau(C, 3, 'ends'),
    'tau GL3, channel + mid (6T)':       lambda C: est_tau(C, 3, 'cubic'),
    'tau GL4, channel + mid (6T)':       lambda C: est_tau(C, 4, 'cubic'),
    'tau exact P, channel (4T+4A)':      lambda C: est_tau(C, 3, 'chan', exactP=True),
    'tau exact P, mid fetch (6T+4A)':    lambda C: est_tau(C, 3, 'mid', exactP=True),
})
NAMES = ['simpson 6T+9A (now)', 'GL3 proxy 4T'] + [n for n in sp.ESTIMATORS if n.startswith('tau')]

if __name__ == '__main__':
    if 'cases' in sys.argv:     # exactly the render tests' cases (Render_SpotProfile_MatchesBruteForce, _AngularProfile_)
        side = ((-3, 0, 6), (1, 0, 0)); behind = ((0, 0.8, 2.9), (0, -0.42, 0.9)); toward = ((0.6, 0.3, 7), (-0.15, -0.05, -1))
        cases = [(2, 0, side, 4), (2, .7, side, 4), (2, .9, side, 4), (2, .7, behind, 4), (2, .7, toward, 1), (2, .9, toward, 1),
                 (2, .8, ((0, 0, 4), (0, 0, -1)), 1), (2, .9, ((.3, .2, 3), (-.1, -.05, -1)), 1), (2, 0, ((0, 0, 4), (0, 0, -1)), 1)]
        for p_, g in ((1, 0), (.5, .5), (4, .5), (1, .8)):
            for v in (side, toward, behind):
                if g > 0.7 and v is behind: continue
                cases.append((p_, g, v, 1))
        names = [n for n in NAMES if 'no pad' not in n and 'exact' not in n]
        agg = {n: {} for n in names}
        for p_, g, (L, D), fi in cases:
            dirs, _ = sp.rays_for(48, 60, 5, 2)
            R = sp.setup(L, D, dirs, 30, 60, g); R.radial = None; R.proxy = None
            P = sp.power(p_); ref = sp.reference(R, P); keep = ref * sp.glow_scale(R, fi) >= 0.02
            C = sp.Ctx(R, P, np.float32)
            for n in names:
                e = np.abs(sp.ESTIMATORS[n](C).astype(float)[keep] / ref[keep] - 1) * 100
                a = agg[n].setdefault(p_, [0, 0]); a[0] = max(a[0], e.max()); a[1] = max(a[1], e.mean())
                if 'detail' in sys.argv: print(f'  p={p_} g={g} L={L} {n:34s} {e.max():6.2f}/{e.mean():5.2f}')
        print('the render tests cases only: worst / mean % (max over the cases of each curve)')
        print(f'{"estimator":34s}' + ''.join(f'   x^{c:<10}' for c in (2, 1, .5, 4)))
        for n in names:
            print(f'{n:34s}' + ''.join(f'  {agg[n][c][0]:5.1f}/{agg[n][c][1]:4.1f}  ' for c in (2, 1, .5, 4)))
    elif 'tests' in sys.argv:
        accuracy.run(names=NAMES, step=5, start=2, gs=(0, 0.7, 0.8, 0.9))
    elif 'curves' in sys.argv:
        for label, rad in [('flat to 0.7 then smoothstep down', lambda r: 1 - np.clip((r - 0.7) / 0.3, 0, 1) ** 2 * (3 - 2 * np.clip((r - 0.7) / 0.3, 0, 1))),
                           ('steep (1 - rho)^4', lambda r: (1 - r) ** 4), ('linear 1 - rho', lambda r: 1 - r)]:
            print('RADIAL CURVE:', label)
            accuracy.run(names=['simpson 6T+9A (now)', 'tau GL3, mid fetch (6T)', 'tau GL3, integrand channel (4T)', 'tau GL3, channel + mid (6T)'], radial=rad)
    else:
        accuracy.run(names=NAMES)
