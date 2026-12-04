"""Round 3: option A with rays that miss the inner cone as ONE part (signed tau through the peak, where P(xp - tau^2) is
smooth), so a miss costs one part like the unprofiled quadrature's single segment. Hits: two parts + the inner table part."""
import sys, os, numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import tau
from tau import sp, accuracy

def est_unsplit(C, n_miss=3, n_hit=3, mid=False):
    dt = C.dt; R = C.R64
    xp, alpha = tau.geometry(C)
    speak = np.where(C.a > 1e-6 * np.sqrt(C.h2 + 1e-12), C.b * C.h2 / np.where(C.a > 0, C.a, 1), np.where(C.b >= 0, np.inf, -np.inf))
    def stau(s):   # signed: negative before the peak
        return np.where(s < speak, -1, 1).astype(dt) * np.sqrt(np.maximum(xp - C.x(s), 0))
    def part(s0, s1, n):
        xi, wi = sp.gl(n)
        t0 = stau(s0); t1 = stau(s1)
        eta = (t1 - t0) * dt(0.5); tm = (t0 + t1) * dt(0.5); aeta = np.abs(eta)
        dW = C.tab(s0, s1)
        def wend(s, t):
            return np.asarray(sp.weight(R, s.astype(float)), dt) * np.sqrt(2 / alpha) / np.sqrt(np.maximum(1 - t * t / (2 * alpha), dt(1e-6)))
        w0 = wend(s0, t0); w1 = wend(s1, t1)
        mean = dW / np.maximum(aeta, dt(1e-20))
        c = dt(0.75) * (mean - (w0 + w1))
        c = np.clip(c, -dt(0.5) * np.minimum(w0, w1) - dt(0.25) * np.abs(w1 - w0), 3 * mean)
        tot = 0
        for x_, w_ in zip(xi, wi):
            q = np.maximum((w0 + w1) * dt(0.5) + (w1 - w0) * dt(0.5 * x_) + c * dt(1 - x_ * x_), 0)
            t = tm + eta * dt(x_)
            tot = tot + dt(w_) * q * np.asarray(C.P(xp - t * t), dt)
        return np.where(aeta > 1e-7, aeta * tot, dW * np.asarray(C.P(xp - tm * tm), dt))
    hit = part(C.near, C.A, n_hit) + C.tab(C.A, C.B) + part(C.B, C.far, n_hit)
    miss = part(C.near, C.far, n_miss)
    return np.where(C.hit, hit, miss)

sp.ESTIMATORS.update({
    'A unsplit misses, GL3/GL3 (2-4T)': lambda C: est_unsplit(C, 3, 3),
    'A unsplit misses, GL4/GL3 (2-4T)': lambda C: est_unsplit(C, 4, 3),
    'A unsplit misses, GL5/GL3 (2-4T)': lambda C: est_unsplit(C, 5, 3),
})
NAMES = ['simpson 6T+9A (now)', 'tau GL3, integrand channel (4T)'] + [n for n in sp.ESTIMATORS if n.startswith('A unsplit')]
if __name__ == '__main__':
    if 'cont' in sys.argv:
        import cont_lib
    elif 'harsh' in sys.argv:
        accuracy.run(names=NAMES)
    else:
        tau.NAMES[:] = NAMES; sys.argv.append('cases')
        exec(open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'tau.py')).read().split("if __name__ == '__main__':")[1].replace('\n    ', '\n').replace("names = [n for n in NAMES if 'no pad' not in n and 'exact' not in n]", "names = NAMES"), dict(globals(), **vars(tau)))
