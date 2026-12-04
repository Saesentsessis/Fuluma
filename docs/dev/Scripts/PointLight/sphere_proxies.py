"""Point light proxy candidates: banded sphere (MeshGen's half sphere + reflection) vs octahedron sphere.

Per mesh: vertices, triangles, inflation = 1 / (smallest distance from the centre to a triangle's plane) (the scale
that makes the flat faces enclose the unit sphere), and the proxy's screen coverage relative to the sphere's,
estimated as the inflated mesh's mean projected area over many directions divided by pi (overdraw of a far light).
"""
import math
import numpy as np

# ---------- MeshGen ports ----------

def bridge(a0, ca, b0, cb):
    tris = []
    if ca == cb:
        for i in range(ca):
            a, b = a0 + i, b0 + i
            an, bn = a0 + (i + 1) % ca, b0 + (i + 1) % cb
            tris += [(a, b, an), (b, bn, an)]
        return tris
    if ca == 2 * cb:
        for i in range(cb):
            a, b = a0 + 2 * i, b0 + i
            a1, a2, bn = a0 + (2 * i + 1) % ca, a0 + (2 * i + 2) % ca, b0 + (i + 1) % cb
            tris += [(a, b, a1), (a1, b, a2), (b, bn, a2)]
        return tris
    if cb == 2 * ca:
        for i in range(ca):
            a, b = a0 + i, b0 + 2 * i
            an, b1, b2 = a0 + (i + 1) % ca, b0 + (2 * i + 1) % cb, b0 + (2 * i + 2) % cb
            tris += [(a, b, an), (b, b1, an), (b1, b2, an)]
        return tris
    # generic Bresenham walk
    endA, endB = a0 + ca, b0 + cb
    stepA, stepB = cb << 1, ca << 1
    err, curA, curB = ca, a0, b0
    out = []
    for _ in range(ca + cb):
        advA = err >= 0
        first = curA if advA else curB
        if advA:
            curA += 1
        else:
            curB += 1
        out.append([first, curB, curA])
        err += -stepA if advA else stepB
    for t in reversed(out):
        if t[1] == endB:
            t[1] = b0
        else:
            break
    for t in reversed(out):
        if t[2] == endA:
            t[2] = a0
        else:
            break
    return [tuple(t) for t in out]


def half_sphere(bands):
    verts, starts = [], []
    k = len(bands)
    step = (math.pi / 2) / k
    offset = 0.0
    for b, n in enumerate(bands):
        starts.append(len(verts))
        ang = math.pi / 2 - step * b
        r, z = math.sin(ang), math.cos(ang)
        vs = 2 * math.pi / n
        for i in range(n):
            a = offset + vs * i
            verts.append((r * math.cos(a), r * math.sin(a), z))
        offset += vs * 0.5
    apex = len(verts)
    verts.append((0.0, 0.0, 1.0))
    tris = []
    for b in range(k - 1, 0, -1):
        tris += bridge(starts[b - 1], bands[b - 1], starts[b], bands[b])
    top, cnt = starts[-1], bands[-1]
    prev = top + cnt - 1
    for i in range(cnt):
        cur = top + i
        tris.append((apex, cur, prev))
        prev = cur
    return verts, tris


def lower_start(count, prev_count, upper_angle, prev_lower):
    step = 2 * math.pi / count
    coarser = 2 * math.pi / min(count, prev_count)
    target = math.pi / prev_count
    base = upper_angle + math.pi - prev_lower
    s = round((target - base) / step)
    off = base + s * step
    if off < -1e-4:
        s += 1
    elif off >= coarser - 1e-4:
        s -= 1
    return s % count


def banded_sphere(bands):
    verts, tris = half_sphere(bands)
    half_v, eq = len(verts), bands[0]
    lower = []
    up = eq
    prev_count, prev_up, prev_low = eq, 0.0, 0.0
    for b in range(1, len(bands)):
        n = bands[b]
        ua = prev_up + math.pi / prev_count
        s = lower_start(n, prev_count, ua, prev_low)
        for j in range(n):
            x, y, z = verts[up + (j + s) % n]
            lower.append((-x, -y, -z))
        prev_low = ua + math.pi + 2 * math.pi * s / n
        prev_up, prev_count = ua, n
        up += n
    lower.append((0.0, 0.0, -1.0))
    shift = half_v - eq
    low_tris = []
    for a, b, c in tris:
        m = lambda i: i if i < eq else i + shift
        low_tris.append((m(a), m(c), m(b)))
    return verts + lower, tris + low_tris


def cubic(p):
    t = np.abs(p)
    w = t * (math.pi / 2 + t * ((3 - math.pi) + t * (math.pi / 2 - 2)))
    v = np.sign(p) * w
    return v / np.linalg.norm(v)


def octa_sphere(res):
    n = res + 1
    verts, starts = [], []
    for level in range(2 * n + 1):
        w = min(level, 2 * n - level)
        starts.append(len(verts))
        z = (1 - w / n) * np.sign(n - level)
        if w == 0:
            verts.append((0.0, 0.0, float(z)))
            continue
        corners = [(1, 0), (0, 1), (-1, 0), (0, -1)]
        for q in range(4):
            f, t = np.array(corners[q]), np.array(corners[(q + 1) % 4])
            for s in range(w):
                xy = (w - s) / n * f + s / n * t
                verts.append(tuple(cubic(np.array([xy[0], xy[1], z]))))
    tris = []
    def band(outer, inner, flip):
        w = min(outer, 2 * n - outer)
        oc, iw = 4 * w, w - 1
        ic = max(4 * iw, 1)
        for q in range(4):
            for s in range(w):
                oa = starts[outer] + (q * w + s) % oc
                ob = starts[outer] + (q * w + s + 1) % oc
                ia = starts[inner] + (q * iw + s) % ic
                tris.append((oa, ia, ob) if flip else (oa, ob, ia))
                if s < w - 1:
                    ib = starts[inner] + (q * iw + s + 1) % ic
                    tris.append((ia, ib, ob) if flip else (ia, ob, ib))
    for L in range(1, n + 1):
        band(L, L - 1, False)
    for L in range(n, 2 * n):
        band(L, L + 1, True)
    return verts, tris

# ---------- metrics ----------

rng = np.random.default_rng(1)
DIRS = rng.normal(size=(400, 3))
DIRS /= np.linalg.norm(DIRS, axis=1, keepdims=True)


def metrics(verts, tris):
    v = np.array(verts)
    t = np.array(tris)
    a, b, c = v[t[:, 0]], v[t[:, 1]], v[t[:, 2]]
    n = np.cross(b - a, c - a)
    area2 = np.linalg.norm(n, axis=1)
    nn = n / area2[:, None]
    d = np.einsum("ij,ij->i", nn, a)
    if (d < 0).all():
        d = -d
    assert (d > 0).all(), "faces disagree"
    inflation = 1 / d.min()
    # projected area of the (convex) proxy along a direction = half the sum of |n . dir| * area.
    proj = 0.5 * np.abs(nn @ DIRS.T).T @ (area2 / 2)
    coverage = (inflation ** 2) * proj.mean() / math.pi
    return len(verts), len(tris), inflation, coverage


rows = []
for bands in [(3,), (4,), (6, 4), (8, 4), (6, 3), (10, 7, 4), (8, 6, 4), (12, 9, 7, 4), (16, 12, 9, 7, 4), (12, 8, 4), (16, 8, 4)]:
    rows.append(("banded " + ",".join(map(str, bands)),) + metrics(*banded_sphere(list(bands))))
for res in range(0, 6):
    rows.append((f"octahedron res {res}",) + metrics(*octa_sphere(res)))

rows.sort(key=lambda r: r[1])
print(f"{'mesh':<26}{'verts':>6}{'tris':>6}{'inflation':>11}{'coverage':>10}")
for name, nv, nt, inf, cov in rows:
    print(f"{name:<26}{nv:>6}{nt:>6}{inf:>11.4f}{cov:>10.3f}")
