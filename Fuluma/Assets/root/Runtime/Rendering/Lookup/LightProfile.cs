#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// How a light's haze scatters and fades, for every light type: lights bake it into the chord lookup table (one slice
	/// per profile in use). A light takes a profile through its store (<c>LightStore.SetProfile</c>, or the components'
	/// Profile); without one it draws with the render feature's own Scattering settings.
	/// </summary>
	/// <remarks>
	/// Spot lights also take a <see cref="SpotLightProfile"/>, which adds the penumbra's shape. Changing a profile rebakes
	/// its slices on the next frame, except for its colors (and color mode), which only rewrite the profile's colors.
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// ChangeCount only grows (the passes compare it for equality), so keeping it across play mode switches is harmless.
	[NoAutoStaticsCleanup]
#endif
	[CreateAssetMenu(fileName = "New Light Profile", menuName = "Saesentsessis/Fuluma/Light Profile")]
	public class LightProfile : ScriptableObject
	{
		/// <summary>
		/// Samples of <see cref="RadialProfile"/> baked per profile, over the distance from the lamp 0 to the range.
		/// </summary>
		internal const int CurveSamples = 256;

		/// <summary>
		/// Changes whenever any profile's version changes or a profile is destroyed: the light passes skip their per-profile
		/// loops while it, and their store's profile table, stay the same.
		/// </summary>
		internal static int ChangeCount { get; private set; }

		/// <summary>
		/// A curve's keys hashed (an Inspector edit changes the curve in place).
		/// </summary>
		internal static int CurveHash(AnimationCurve curve)
		{
			if (curve == null)
				return 0;

			var hash = 17 + (int)curve.preWrapMode * 3 + (int)curve.postWrapMode * 7;
			for (var i = 0; i < curve.length; i++)
			{
				var key = curve[i];
				hash = System.HashCode.Combine(hash, key.time, key.value, key.inTangent, key.outTangent, key.inWeight, key.outWeight,
					(int)key.weightedMode);
			}

			return hash;
		}

		/// <summary>
		/// Advances <see cref="ChangeCount"/>.
		/// </summary>
		private protected static void CountChange() => ChangeCount++;

		[Tooltip("What the lookup tables are baked from: the light model, the model with an authored radial profile, or a texture you provide.")]
		[SerializeField] private LightProfileSource source = LightProfileSource.Model;

		[Tooltip("How strongly the haze scatters onward (Henyey-Greenstein's mean cosine): 0 is every direction alike. Model and Curve sources.")]
		[SerializeField, Range(0f, PointLightChordTable.MaxAnisotropy)] private float anisotropy;

		[Tooltip("Curve source: the haze's brightness over the distance from the lamp, 0 at the lamp to 1 at the range, in place of the distance falloff's window. Values past the range count as 0.")]
		[SerializeField] private AnimationCurve radialProfile = AnimationCurve.EaseInOut(0f, 1f, 1f, 0f);

		[Tooltip("Raw Table source: the point light chord table itself (format in the package documentation, LightProfile.md). Any size and format; resampled into the table, and baked to a CPU table only when readable.")]
		[SerializeField] private Texture2D rawTable;

		[Tooltip("How the glow is colored on top of the light's color: None, or Two-Color Gradient (a core color mixed into an edge color by the Blend curve over the distance from the lamp).")]
		[SerializeField] private LightProfileColorMode colorMode = LightProfileColorMode.None;

		[Tooltip("Two-Color Gradient: the glow's color at the lamp (Blend 0), multiplied by the light's color.")]
		[SerializeField, ColorUsage(false, true)] private Color coreColor = Color.white;

		[Tooltip("Two-Color Gradient: the glow's color where Blend is 1, multiplied by the light's color.")]
		[SerializeField, ColorUsage(false, true)] private Color edgeColor = Color.white;

		[Tooltip("Two-Color Gradient: the mix from the core color (0) to the edge color (1) over the distance from the lamp, 0 at the lamp to 1 at the range. Values are clamped to 0..1.")]
		[SerializeField] private AnimationCurve colorBlend = AnimationCurve.Linear(0f, 0f, 1f, 1f);

		[Tooltip("Raw Table source with Two-Color Gradient: the blend-weighted chord table (the Raw Table's integral with the Blend weight inside it; same format). Without it the profile draws uncolored.")]
		[SerializeField] private Texture2D rawGradientTable;

		// What OnValidate last saw, hashed per version (an Inspector edit doesn't say which field changed).
		[System.NonSerialized] private int _seenTableHash;
		[System.NonSerialized] private int _seenGradientHash;
		[System.NonSerialized] private int _seenColorHash;
		[System.NonSerialized] private bool _seen;

		[System.NonSerialized] private int _tableVersion;
		[System.NonSerialized] private int _gradientVersion;
		[System.NonSerialized] private int _colorVersion;

		/// <summary>
		/// What the lookup tables are baked from.
		/// </summary>
		public LightProfileSource Source
		{
			get => source;
			set
			{
				source = value;
				TableVersion++;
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
				TableVersion++;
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
				TableVersion++;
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
				TableVersion++;
			}
		}

		/// <summary>
		/// How the glow is colored on top of the light's color.
		/// </summary>
		public LightProfileColorMode ColorMode
		{
			get => colorMode;
			set
			{
				colorMode = value;
				ColorVersion++;
			}
		}

		/// <summary>
		/// <see cref="LightProfileColorMode.TwoColorGradient"/>: the color at Blend 0 (sRGB as the Inspector shows it; HDR).
		/// </summary>
		public Color CoreColor
		{
			get => coreColor;
			set
			{
				coreColor = value;
				ColorVersion++;
			}
		}

		/// <summary>
		/// <see cref="LightProfileColorMode.TwoColorGradient"/>: the color at Blend 1 (sRGB as the Inspector shows it; HDR).
		/// </summary>
		public Color EdgeColor
		{
			get => edgeColor;
			set
			{
				edgeColor = value;
				ColorVersion++;
			}
		}

		/// <summary>
		/// <see cref="LightProfileColorMode.TwoColorGradient"/>: the mix from <see cref="CoreColor"/> (0) to
		/// <see cref="EdgeColor"/> (1) over the distance from the lamp (0 at the lamp, 1 at the range), clamped to 0..1.
		/// </summary>
		public AnimationCurve ColorBlend
		{
			get => colorBlend;
			set
			{
				colorBlend = value;
				GradientVersion++;
			}
		}

		/// <summary>
		/// <see cref="LightProfileSource.RawTable"/> with <see cref="LightProfileColorMode.TwoColorGradient"/>: the
		/// blend-weighted chord table, in <see cref="RawTable"/>'s format.
		/// </summary>
		public Texture2D RawGradientTable
		{
			get => rawGradientTable;
			set
			{
				rawGradientTable = value;
				GradientVersion++;
			}
		}

		/// <summary>
		/// Bumped when what the chord table is baked from changes (source, anisotropy, radial profile, raw table;
		/// <see cref="MarkChanged"/>): the profile's chord and gradient slices rebake.
		/// </summary>
		internal int TableVersion
		{
			get => _tableVersion;
			private set
			{
				_tableVersion = value;
				CountChange();
			}
		}

		/// <summary>
		/// Bumped when what only a colored slice adds changes (Blend curve, raw gradient table; <see cref="MarkChanged"/>): the
		/// profile's colored slice rebakes (<see cref="LookupTableKind.PointColored"/>), a chord slice of it stays.
		/// </summary>
		internal int GradientVersion
		{
			get => _gradientVersion;
			private set
			{
				_gradientVersion = value;
				CountChange();
			}
		}

		/// <summary>
		/// Bumped when the colors or the color mode change: no slice rebakes, the passes rewrite the profile's color texels
		/// (and pick the colored draws by the mode).
		/// </summary>
		internal int ColorVersion
		{
			get => _colorVersion;
			private set
			{
				_colorVersion = value;
				CountChange();
			}
		}

		/// <summary>
		/// Whether the profile draws with its two-color gradient: the mode is on, and a Raw Table profile has its gradient
		/// table.
		/// </summary>
		internal bool HasTwoColorGradient
			=> colorMode == LightProfileColorMode.TwoColorGradient && (source != LightProfileSource.RawTable || rawGradientTable != null);

		/// <summary>
		/// A destroyed profile reads as none: the passes look at their profiles again.
		/// </summary>
		protected virtual void OnDestroy() => CountChange();

		/// <summary>
		/// Has every pass rebake this profile, after changing its curves in place or its raw tables' pixels (colors need
		/// nothing: the passes read them every frame).
		/// </summary>
		public void MarkChanged()
		{
			TableVersion++;
			GradientVersion++;
		}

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

		/// <summary>
		/// The gradient table's radial weight at <paramref name="destination"/>.Length points from the lamp (0) to the range
		/// (1): the profile's radial weight (the Curve source's curve, else the model's window squared) times the Blend curve
		/// clamped to 0..1. Baked like a Curve source's profile, with the profile's anisotropy.
		/// </summary>
		internal void SampleGradientWeight(System.Span<float> destination, in PointLightChordModel model)
		{
			for (var i = 0; i < destination.Length; i++)
			{
				var x = (float)i / (destination.Length - 1);
				float radial;
				if (source == LightProfileSource.Curve)
				{
					radial = radialProfile != null ? radialProfile.Evaluate(x) : (1f - x * x) * (1f - x * x);
				}
				else
				{
					var x2 = x * x;
					var window = Unity.Mathematics.math.saturate(1f - (model.UnityFalloff ? x2 * x2 : x2));
					radial = window * window;
				}

				var blend = colorBlend != null ? Unity.Mathematics.math.saturate(colorBlend.Evaluate(x)) : x;
				destination[i] = radial * blend;
			}
		}

		/// <summary>
		/// Clamps an Inspector edit and bumps the versions whose fields changed, so a color edit rebakes nothing (the lookup
		/// slices rebake only for their own inputs). Subclasses call it first.
		/// </summary>
		protected virtual void OnValidate()
		{
			anisotropy = PointLightChordTable.ClampAnisotropy(anisotropy);

			var table = System.HashCode.Combine((int)source, anisotropy, CurveHash(radialProfile), rawTable != null ? rawTable.GetHashCode() : 0);
			var gradient = System.HashCode.Combine(CurveHash(colorBlend), rawGradientTable != null ? rawGradientTable.GetHashCode() : 0);
			var color = System.HashCode.Combine((int)colorMode, coreColor, edgeColor);
			if (_seen == false || table != _seenTableHash)
				TableVersion++;
			if (_seen == false || gradient != _seenGradientHash)
				GradientVersion++;
			if (_seen == false || color != _seenColorHash)
				ColorVersion++;

			_seen = true;
			_seenTableHash = table;
			_seenGradientHash = gradient;
			_seenColorHash = color;
		}
	}
}
