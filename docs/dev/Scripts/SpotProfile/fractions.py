"""Share of lit pixels where fetches are duplicates: rays missing the inner cone (A = B), empty penumbra parts."""
import sys, os, numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from spotprof import *
for inner in (30, 40):
    for v, (L, D, fi) in VIEWS.items():
        dirs, _ = rays_for(128)
        R = setup(L, D, dirs, inner, 60, 0)
        miss = ~R.hit
        e0 = (R.A - R.near) < 1e-6; e1 = (R.far - R.B) < 1e-6
        print(f'inner {inner} {v:13s} lit {R.mask.mean()*100:5.1f}% of pixels; of those: miss inner {miss.mean()*100:5.1f}%, first part empty {e0.mean()*100:5.1f}%, last part empty {e1.mean()*100:5.1f}%')
