"""Point light chord integral as a 2D lookup table Q(h, sin(phi)), vs a fine reference.
r = 1, e = 0.02. glow = Q-difference / (4 pi H). Table coords: x = h^2 (or h), y = sin(phi) remapped to [0,1]."""
import numpy as np

E = 0.02
rng = np.random.default_rng(1)

def integrand(h, phi, g, kind):
    H = np.sqrt(h * h + E * E)
    s = H * np.tan(phi)
    d2 = h * h + s * s
    if kind == "unity":
        w = np.clip(1 - d2 * d2, 0, 1)
    else:
        w = np.clip(1 - d2, 0, 1)
    c = -s / np.sqrt(np.maximum(d2, 1e-12))
    ph = (1 - g * g) / (1 + g * g - 2 * g * c) ** 1.5 if g > 0 else 1.0
    return w * w * ph

N = 20001
PHI = np.linspace(-np.pi / 2, np.pi / 2, N)

def cumulative(h, g, kind):
    f = integrand(h, PHI[1:-1], g, kind)
    f = np.concatenate(([0.0], f, [0.0]))
    dphi = PHI[1] - PHI[0]
    c = np.concatenate(([0.0], np.cumsum((f[1:] + f[:-1]) * 0.5 * dphi)))
    return c

def build(g, nh, ns, hmap, ymap, kind="range"):
    hs = np.linspace(0, 1, nh)
    h_vals = hs ** 2 if hmap == "sq" else hs   # table row -> h
    ys = np.linspace(0, 1, ns)
    # y coordinate -> sin(phi)
    if ymap == "sin":
        sinp = ys * 2 - 1
    elif ymap == "phi":
        sinp = np.sin((ys * 2 - 1) * np.pi / 2)
    elif ymap == "half":
        sinp = np.sin(2 * np.arctan(ys * 2 - 1))
    phi_nodes = np.arcsin(np.clip(sinp, -1, 1))
    tab = np.empty((nh, ns))
    for i, h in enumerate(h_vals):
        c = cumulative(h, g, kind)
        tab[i] = np.interp(phi_nodes, PHI, c)
    return tab

def quant(tab, fmt):
    if fmt == "f32": return tab
    if fmt == "f16": return tab.astype(np.float16).astype(np.float64)
    if fmt == "unorm16":
        m = tab.max()
        return np.round(tab / m * 65535) / 65535 * m

def lookup(tab, hmap, ymap, h, sinp):
    nh, ns = tab.shape
    x = np.sqrt(h) if hmap == "sq" else h
    if ymap == "sin": y = (sinp + 1) / 2
    elif ymap == "half": y = (np.tan(np.arcsin(sinp) / 2) + 1) / 2
    else: y = (np.arcsin(sinp) / (np.pi / 2) + 1) / 2
    fx = x * (nh - 1); fy = y * (ns - 1)
    i0 = np.clip(np.floor(fx).astype(int), 0, nh - 2); j0 = np.clip(np.floor(fy).astype(int), 0, ns - 2)
    tx = fx - i0; ty = fy - j0
    return (tab[i0, j0] * (1 - tx) * (1 - ty) + tab[i0 + 1, j0] * tx * (1 - ty)
            + tab[i0, j0 + 1] * (1 - tx) * ty + tab[i0 + 1, j0 + 1] * tx * ty)

def test(g, nh, ns, hmap, ymap, fmt, kind="range", rays=4000):
    tab = quant(build(g, nh, ns, hmap, ymap, kind), fmt)
    hh = rng.uniform(0.0, 1.0, rays) ** 2
    hh = np.minimum(hh, 0.999)
    # chord ends in phi, anywhere in [-pi/2, pi/2] (scene depth cuts, camera inside, clip boxes)
    p = np.sort(rng.uniform(-np.pi / 2, np.pi / 2, (rays, 2)), axis=1)
    errs = []; rel_total = []
    for h, (p0, p1) in zip(hh, p):
        c = cumulative(h, g, kind)
        truth = np.interp(p1, PHI, c) - np.interp(p0, PHI, c)
        total = c[-1]
        lut = lookup(tab, hmap, ymap, h, np.sin(p1)) - lookup(tab, hmap, ymap, h, np.sin(p0))
        H = np.sqrt(h * h + E * E)
        # glow scaled by 1/H: compare in glow units relative to the brightest glow any ray of this light can give (h = 0)
        errs.append(abs(lut - truth) / H)
        rel_total.append((truth / H, lut / H))
    errs = np.array(errs)
    tr = np.array([t for t, _ in rel_total])
    peak = 1 / E * 1.0 * 0 + max(np.max(tr), 1e-9)       # brightest ray in this sample
    vis = tr > 0.01 * peak
    rel = errs[vis] / tr[vis]
    return (np.mean(errs) / peak * 100, np.percentile(errs, 99) / peak * 100, np.max(errs) / peak * 100,
            np.mean(rel) * 100, np.percentile(rel, 99) * 100, vis.mean() * 100)

if __name__ == "__main__":
    print("err% of brightest ray: mean / p99 / max  |  relative to the ray (rays >= 1% of peak): mean / p99")
    for kind in ["range"]:
        for g in [0.0, 0.3, 0.6, 0.8, 0.9]:
            for (nh, ns, hm, ym, fmt) in [(32, 64, "sq", "sin", "f32"), (64, 128, "sq", "sin", "f32"),
                                           (64, 128, "lin", "sin", "f32"), (64, 128, "sq", "phi", "f32"),
                                           (64, 128, "sq", "sin", "f16"), (64, 128, "sq", "sin", "unorm16")]:
                r = test(g, nh, ns, hm, ym, fmt, kind, rays=1500)
                print(f"g={g} {nh}x{ns} h:{hm} y:{ym} {fmt:8s} {r[0]:.3f} / {r[1]:.3f} / {r[2]:.3f}  |  {r[3]:.2f} / {r[4]:.2f}")
