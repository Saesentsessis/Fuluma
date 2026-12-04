"""Robustness of the candidate over the light's range (float32 overflow / underflow): isotropic and HG (4 nodes), both
falloffs and lamps, ranges from 0.01 to 10000 world units. Prints the worst relative error (%) over the rays worth at
least 1% of the scene's brightest (grazing rays left out: their error is the closed form's cancellation at any range).

Run: python verify_ranges.py
"""
import numpy as np
from scenes32 import build, reference
from shader_emulation import *
from verify_isotropic import stats

SCENES = ("far", "inside", "inside_close", "depth", "lamp", "lamp_depth", "pieces")

if __name__ == "__main__":
    print(f"{'range':>8}{'falloff':>9}{'lamp':>8}{'iso now':>10}{'iso new':>10}{'HG 0.8 now 5':>14}{'HG 0.8 new 4':>14}{'non-finite':>12}")
    for light_range in (0.01, 0.3, 30.0, 1000.0, 10000.0):
        for unity in (False, True):
            for point_lamp in (False, True):
                worst = np.zeros(4)
                bad = 0
                for scene in SCENES:
                    rng = np.random.default_rng(5)
                    fr, ref_in = build(scene, 1500, rng, light_range, point_lamp)
                    for i, (g, fn) in enumerate(((0.0, lambda: current_scattering(fr, 0.0, unity)),
                                                 (0.0, lambda: new_scattering(fr, 0.0, unity)),
                                                 (0.8, lambda: current_scattering(fr, 0.8, unity, 5)),
                                                 (0.8, lambda: new_scattering(fr, 0.8, unity, 4)))):
                        ref = reference(ref_in, g, unity, point_lamp, panels=60)
                        with np.errstate(all="ignore"):
                            v = fn()
                        if i in (1, 3):
                            bad += int((~np.isfinite(v[ref_in["valid"]])).sum())
                        worst[i] = max(worst[i], stats(np.nan_to_num(v), ref, ref_in["valid"])[0])
                print(f"{light_range:>8g}{'Unity' if unity else 'range':>9}{'point' if point_lamp else 'padded':>8}"
                      f"{worst[0]:>10.4f}{worst[1]:>10.4f}{worst[2]:>14.2f}{worst[3]:>14.2f}{bad:>12}")
