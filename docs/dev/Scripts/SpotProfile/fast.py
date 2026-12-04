"""Fast candidates for profiled lights (fewer fetches / less ALU than Accurate)."""
import sys, os, numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import spotprof as sp, accuracy

def whole(C, n):   # one table difference over [near, far] x weighted GL mean of the clamped P: 2T, no split at all
    num, den, _ = sp._part_ratio(C, C.near, C.far, n, 'full')
    return C.tab(C.near, C.far) * num / np.maximum(den, C.dt(1e-30))

sp.ESTIMATORS.update({
    'whole segment GL3 w*p 2T':  lambda C: whole(C, 3),
    'whole segment GL5 w*p 2T':  lambda C: whole(C, 5),
    'peak split GL2 w*p 3T':     lambda C: sp.est_gl_ratio(C, 2, 'full', split_inner=False),
    'peak split GL3 w*p 3T':     lambda C: sp.est_gl_ratio(C, 3, 'full', split_inner=False),
})
names = ['fast: mean M(x) 2T+1A (now)', 'whole segment GL3 w*p 2T', 'whole segment GL5 w*p 2T', 'peak split GL2 w*p 3T',
         'peak split GL3 w*p 3T', 'GL2 ratio, window*phase 4T', 'GL3 proxy 4T']
accuracy.run(names=names)
