using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Tests.Editor.Utils
{
	/// <summary>
	/// The feature's light model settings for a brute-force comparison; default: isotropic, range-scaled falloff, no glare.
	/// </summary>
	internal readonly struct LightModel
	{
		public readonly ScatteringPhase Phase;
		public readonly float Anisotropy;
		public readonly DistanceFalloff Falloff;
		public readonly LampGlare Glare;

		public LightModel(ScatteringPhase phase, float anisotropy, DistanceFalloff falloff, LampGlare glare)
		{
			Phase = phase;
			Anisotropy = anisotropy;
			Falloff = falloff;
			Glare = glare;
		}

		/// <summary>
		/// 4 pi times the phase function at the scattering angle's cosine <paramref name="cosScatter"/>.
		/// </summary>
		public float PhaseRelativeToIsotropic(float cosScatter)
		{
			if (Phase != ScatteringPhase.HenyeyGreenstein)
				return 1f;

			var g = Anisotropy;
			return (1f - g * g) / math.pow(1f + g * g - 2f * g * cosScatter, 1.5f);
		}
	}
}
