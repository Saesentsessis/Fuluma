"""World-space float32 fragments for the scenes of reference.py, and their float64 reference."""
import numpy as np
from reference import make_rays, brute_force, padded_h2
from shader_emulation import Fragment, f32


def random_rotation(rng):
    q, _ = np.linalg.qr(rng.normal(size=(3, 3)))
    return q


def build(scene, n, rng, light_range=1.0, point_lamp=False):
    """Returns (fragment, reference inputs): rays of `scene` scaled to the range, rotated arbitrarily, rounded to
    float32 like the varyings; the reference re-derives h, tc, near and far in float64 from those rounded inputs."""
    r = make_rays(scene, n, rng)
    n = r["h"].size
    rot = random_rotation(rng)
    # camera at (h, 0, -tc) looking along +z, in range units
    o = np.stack([r["h"], np.zeros(n), -r["tc"]]) * light_range
    d = np.stack([np.zeros(n), np.zeros(n), np.ones(n)])
    o = rot @ o
    d = rot @ d * rng.uniform(0.5, 30.0, size=n)        # the interpolated view vector isn't normalized
    scene_distance = r["far"] * light_range
    # an uncut chord: the scene is behind the sphere
    c = np.sqrt(np.maximum(1 - r["h"] ** 2, 0))
    uncut = np.isclose(r["far"], r["tc"] + c, rtol=0, atol=1e-12)
    scene_distance = np.where(uncut, 1e30, scene_distance)
    near_override = None
    if scene == "pieces":
        near_override = (r["near"] * light_range).astype(f32)
    o32 = o.astype(f32)
    d32 = d.astype(f32)
    fr = Fragment(o32, d32, np.full(n, light_range, f32), scene_distance.astype(f32), point_lamp)

    # float64 reference from the rounded inputs
    o64 = o32.astype(np.float64)
    d64 = d32.astype(np.float64)
    d64 /= np.linalg.norm(d64, axis=0, keepdims=True)
    R = float(f32(light_range))
    tc = -(o64 * d64).sum(axis=0)
    closest = o64 + d64 * tc
    h2 = (closest * closest).sum(axis=0)
    half = np.sqrt(np.maximum(R * R - h2, 0))
    near = np.maximum(tc - half, 0)
    far = np.minimum(tc + half, scene_distance.astype(f32).astype(np.float64))
    if near_override is not None:
        near = near_override.astype(np.float64)
        fr.near = near_override
        fr.hit = (fr.h2 < fr.range2) & (fr.far > fr.near)
    valid = (h2 < R * R) & (far > near) & fr.hit
    ref_in = dict(h2=h2 / (R * R), s0=(near - tc) / R, s1=(far - tc) / R, valid=valid, R=R)
    return fr, ref_in


def reference(ref_in, g, unity, point_lamp, panels=80):
    v = brute_force(ref_in["h2"], ref_in["s0"], np.maximum(ref_in["s1"], ref_in["s0"]), g, unity, point_lamp, panels)
    return v / ref_in["R"]
