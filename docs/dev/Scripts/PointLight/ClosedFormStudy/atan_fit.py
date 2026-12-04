"""atan(r) on [0, 1] as an odd polynomial r P(r^2): the errors of the polynomials the shaders use, and fits that
minimize the RELATIVE error (the closed form multiplies atan's error by its cancellation, which is largest where the
angle is small: short pieces, grazing rays).

Run: python atan_fit.py
"""
import numpy as np

ATAN_AS = (0.999866, -0.3302995, 0.180141, -0.085133, 0.0208351)       # FXC's atan2, FulumaPointAtan2NonNegativeY
ATAN_4 = (0.9998660, -0.3302995, 0.1801410, -0.0851330)                # FulumaAtan2NonNegativeY (shared, spot lights)


def evaluate(coefficients, r):
    r2 = r * r
    p = np.full_like(r, coefficients[-1])
    for c in coefficients[-2::-1]:
        p = c + r2 * p
    return r * p


def lawson(terms, relative, fixed_first, iterations=400, samples=4001):
    """Weighted least squares iterated towards the minimax fit (Lawson) of atan(r) / r by a polynomial in r^2."""
    r = np.linspace(1e-6, 1.0, samples)
    target = np.arctan(r) / r
    scale = np.ones_like(r) if relative else r           # absolute error of atan = r * error of atan / r
    powers = np.stack([r ** (2 * k) for k in range(terms)], axis=1)
    weights = np.ones_like(r)
    for _ in range(iterations):
        w = np.sqrt(weights) * scale
        if fixed_first:
            c_rest, *_ = np.linalg.lstsq(powers[:, 1:] * w[:, None], (target - 1.0) * w, rcond=None)
            c = np.concatenate([[1.0], c_rest])
        else:
            c, *_ = np.linalg.lstsq(powers * w[:, None], target * w, rcond=None)
        error = np.abs(powers @ c - target) * scale
        weights = weights * error
        weights /= weights.sum()
    return c


def report(name, c):
    r = np.linspace(1e-6, 1.0, 20001)
    e = evaluate(np.asarray(c, np.float64), r) - np.arctan(r)
    e32 = evaluate(np.asarray(c, np.float32), r.astype(np.float32)).astype(np.float64) - np.arctan(r)
    print(f"{name:<44} max abs {np.abs(e).max():.2e}  max rel {np.abs(e / np.arctan(r)).max():.2e}  "
          f"float32: abs {np.abs(e32).max():.2e} rel {np.abs(e32 / np.arctan(r)).max():.2e}")
    print("    " + ", ".join(f"{v:.9g}" for v in c))


if __name__ == "__main__":
    report("FXC / Abramowitz-Stegun 4.4.49 (5 terms)", ATAN_AS)
    report("shared FulumaAtan2NonNegativeY (4 terms)", ATAN_4)
    report("5 terms, minimax relative", lawson(5, True, False))
    report("5 terms, first = 1, minimax relative", lawson(5, True, True))
    report("5 terms, first = 1, minimax absolute", lawson(5, False, True))
    report("4 terms, minimax relative", lawson(4, True, False))
    report("4 terms, minimax absolute", lawson(4, False, False))
    report("4 terms, first = 1, minimax relative", lawson(4, True, True))
    report("6 terms, minimax relative", lawson(6, True, False))
