using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// A <see cref="LightProfile"/> for spot lights: the haze's scattering and falloff as for any light, plus the
	/// <see cref="AngularProfile"/>, the shape of the cone's penumbra. Spot lights take it through their store
	/// (<c>LightStore.SetProfile</c>); a profiled spot light draws through the lookup table. Point lights ignore the
	/// angular profile.
	/// </summary>
	/// <remarks>
	/// A spot light with a plain <see cref="LightProfile"/> draws with the default penumbra (the angular profile
	/// <c>(1 - x)^2</c>). A two-color gradient colors spot lights as it does point lights.
	/// </remarks>
	[CreateAssetMenu(fileName = "New Spot Light Profile", menuName = "Saesentsessis/Fuluma/Spot Light Profile")]
	public class SpotLightProfile : LightProfile
	{
		/// <summary>
		/// <c>(1 - x)^2</c> as a curve: the default penumbra, full at the inner cone and 0 at the outer one (a cubic Hermite
		/// with tangents -2 and 0 is exactly the square).
		/// </summary>
		public static AnimationCurve DefaultAngularProfile() => new(new Keyframe(0f, 1f, -2f, -2f), new Keyframe(1f, 0f, 0f, 0f));

		[Tooltip("The penumbra's brightness from the inner cone (0) to the outer cone (1), clamped to 0-1: the inner cone is always full brightness, so the curve should start at 1. The default is (1 - x) squared, the shape spot lights draw without a profile.")]
		[SerializeField] private AnimationCurve angularProfile = DefaultAngularProfile();

		[System.NonSerialized] private int _seenAngularHash;
		[System.NonSerialized] private bool _seenAngular;
		[System.NonSerialized] private int _angularVersion;

		/// <summary>
		/// The penumbra's brightness over x, 0 at the inner cone to 1 at the outer cone (values are clamped to 0-1). The curve
		/// is the profile's own: change it through this setter (or call <see cref="LightProfile.MarkChanged"/>).
		/// </summary>
		public AnimationCurve AngularProfile
		{
			get => angularProfile;
			set
			{
				angularProfile = value ?? DefaultAngularProfile();
				AngularVersion++;
			}
		}

		/// <summary>
		/// Changes whenever the angular profile does (its row of the angular texture is rewritten, <c>SpotLightProfileFit</c>);
		/// edits to the light profile's own fields change its other versions instead.
		/// </summary>
		internal int AngularVersion
		{
			get => _angularVersion;
			private set
			{
				_angularVersion = value;
				CountChange();
			}
		}

		protected override void OnValidate()
		{
			base.OnValidate();

			var angular = CurveHash(angularProfile);
			if (_seenAngular && angular == _seenAngularHash)
				return;

			_seenAngular = true;
			_seenAngularHash = angular;
			AngularVersion++;
		}
	}
}
