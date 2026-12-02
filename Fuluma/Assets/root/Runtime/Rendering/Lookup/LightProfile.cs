using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// How a light's haze scatters and fades, for every light type: point lights bake it into their chord lookup table
	/// (one slice per profile), spot lights will bake the same description into their own curves. Lights pick a profile by
	/// its position in the render feature's profile list (<c>PointLightData.Profile</c>: 1 for the first entry; 0 is the
	/// feature's own Scattering settings).
	/// </summary>
	/// <remarks>
	/// Point lights draw through it (their chord lookup table, one slice per profile); spot lights don't use profiles yet.
	/// Changing a profile rebakes its slice on the next frame.
	/// </remarks>
	[CreateAssetMenu(fileName = "New Light Profile", menuName = "Saesentsessis/Fuluma/Light Profile")]
	public class LightProfile : ScriptableObject
	{
		/// <summary>
		/// Samples of <see cref="RadialProfile"/> baked per profile, over the distance from the lamp 0 to the range.
		/// </summary>
		internal const int CurveSamples = 256;

		[Tooltip("What the lookup tables are baked from: the light model, the model with an authored radial profile, or a texture you provide.")]
		[SerializeField] private LightProfileSource source = LightProfileSource.Model;

		[Tooltip("How strongly the haze scatters onward (Henyey-Greenstein's mean cosine): 0 is every direction alike. Model and Curve sources.")]
		[SerializeField, Range(0f, PointLightChordTable.MaxAnisotropy)] private float anisotropy;

		[Tooltip("Curve source: the haze's brightness over the distance from the lamp, 0 at the lamp to 1 at the range, in place of the distance falloff's window. Values past the range count as 0.")]
		[SerializeField] private AnimationCurve radialProfile = AnimationCurve.EaseInOut(0f, 1f, 1f, 0f);

		[Tooltip("Raw Table source: the point light chord table itself (format in the package documentation, LightProfile.md). Any size and format; resampled into the table, and baked to a CPU table only when readable.")]
		[SerializeField] private Texture2D rawTable;

		/// <summary>
		/// Bumped on every change, so passes rebake the profile's slice (Inspector edits and the setters).
		/// </summary>
		internal int Version { get; private set; }

		/// <summary>
		/// What the lookup tables are baked from.
		/// </summary>
		public LightProfileSource Source
		{
			get => source;
			set
			{
				source = value;
				Version++;
			}
		}

		/// <summary>
		/// Henyey-Greenstein's mean cosine, 0 (isotropic) to <see cref="PointLightChordTable.MaxAnisotropy"/>.
		/// </summary>
		public float Anisotropy
		{
			get => anisotropy;
			set
			{
				anisotropy = PointLightChordTable.ClampAnisotropy(value);
				Version++;
			}
		}

		/// <summary>
		/// <see cref="LightProfileSource.Curve"/>: brightness over the distance from the lamp as a fraction of the range.
		/// The profile keeps this curve; changing it later needs the setter (or <see cref="MarkChanged"/>) to rebake.
		/// </summary>
		public AnimationCurve RadialProfile
		{
			get => radialProfile;
			set
			{
				radialProfile = value;
				Version++;
			}
		}

		/// <summary>
		/// <see cref="LightProfileSource.RawTable"/>: the user's table texture.
		/// </summary>
		public Texture2D RawTable
		{
			get => rawTable;
			set
			{
				rawTable = value;
				Version++;
			}
		}

		/// <summary>
		/// Has every pass rebake this profile, after changing its curve in place or its raw table's pixels.
		/// </summary>
		public void MarkChanged() => Version++;

		/// <summary>
		/// <see cref="RadialProfile"/> sampled at <see cref="CurveSamples"/> even steps from 0 to 1 into
		/// <paramref name="destination"/> (null curve: the range-scaled window, 1 - x^2 squared).
		/// </summary>
		internal void SampleRadialProfile(System.Span<float> destination)
		{
			for (var i = 0; i < destination.Length; i++)
			{
				var x = (float)i / (destination.Length - 1);
				destination[i] = radialProfile != null ? radialProfile.Evaluate(x) : (1f - x * x) * (1f - x * x);
			}
		}

		private void OnValidate()
		{
			anisotropy = PointLightChordTable.ClampAnisotropy(anisotropy);
			Version++;
		}
	}
}
