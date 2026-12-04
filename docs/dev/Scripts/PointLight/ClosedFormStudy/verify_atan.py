"""What the atan polynomial does to the isotropic closed form (the candidate's s-space form, float32): FXC's 5 terms
(absolute minimax, 1.3e-4 relative at small angles), the same count fitted for relative error, and 4 terms.

Run: python verify_atan.py
"""
import numpy as np
from reference import SCENES
from scenes32 import build, reference
from shader_emulation import *
from verify_isotropic import stats

POLYNOMIALS = {
    "FXC 5 terms (now)": ATAN_AS,
    "5 terms, relative": (0.999973213, -0.331803083, 0.18572827, -0.092748066, 0.0242745848),
    "5 terms, first = 1": (1.0, -0.332204154, 0.187259935, -0.0948671284, 0.0252407897),
    "4 terms, absolute": (0.999213741, -0.321174211, 0.146262576, -0.0389852215),
    "4 terms, truncated (shared)": ATAN_4,
}

if __name__ == "__main__":
    print("max % / mean % over rays worth at least 1% of the scene's brightest; peak: largest absolute error / brightest, %")
    print(f"{'scene':<14}" + "".join(f"{k:>30}" for k in POLYNOMIALS))
    for scene in SCENES:
        rng = np.random.default_rng(11)
        fr, ref_in = build(scene, 4000, rng, 7.3, False)
        ref = reference(ref_in, 0.0, False, False)
        row = f"{scene:<14}"
        for k, c in POLYNOMIALS.items():
            a = stats(new_iso_scattering(fr, False, c), ref, ref_in["valid"])
            row += f"{a[0]:>12.4f}/{a[1]:>8.4f}/{a[2]:>8.4f}"
        print(row)
