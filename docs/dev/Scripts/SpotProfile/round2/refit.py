"""Cost model refit on the 7 phone points: cycles = c + alpha * DXBC mobile units + beta * fetches."""
import numpy as np
pts = [('unprofiled Accurate', 763, 2, 10.19, 36.6), ('unprofiled Fast', 234, 0, 5.38, 17.4), ('trapezoid', 570, 11, 12.34, 36.96),
       ('Simpson', 660, 15, 14.13, 43.91), ('option 1 (D)', 894, 4, 16.21, 56.9), ('Fast A', 250, 3, 5.97, 18.41), ('Fast GL3', 436, 2, 10.77, 29.4)]
U = np.array([p[1] for p in pts], float); F = np.array([p[2] for p in pts], float)
for col, name in ((3, '11T'), (4, '15C')):
    y = np.array([p[col] for p in pts])
    for label, A in (('units + fetches', np.stack([np.ones(7), U, F], 1)), ('units only', np.stack([np.ones(7), U], 1)), ('fetches only', np.stack([np.ones(7), F], 1))):
        co, res, *_ = np.linalg.lstsq(A, y, rcond=None)
        pred = A @ co
        print(name, label, 'coef', np.round(co, 4), 'rms', round(float(np.sqrt(np.mean((pred - y) ** 2))), 2), 'residuals %', np.round((pred / y - 1) * 100, 0))

print('\nSingle-path shaders only (unprofiled Fast, Fast A, Fast GL3: no data-dependent branches), exact solve:')
sel = [1, 5, 6]
for col, name in ((3, '11T'), (4, '15C')):
    A = np.stack([np.ones(3), U[sel], F[sel]], 1); y = np.array([pts[i][col] for i in sel])
    c, a, b = np.linalg.solve(A, y)
    print(f'{name}: c {c:.2f}, {a:.4f} Mcycles per unit, {b:.3f} per fetch (= {b / a:.1f} units)')
    for i, p in enumerate(pts):
        eff = (p[col] - c - b * p[2]) / a
        print(f'   {p[0]:20s} compiled longest {p[1]:4d}, effective units {eff:5.0f} ({eff / p[1] * 100:3.0f}%)')
