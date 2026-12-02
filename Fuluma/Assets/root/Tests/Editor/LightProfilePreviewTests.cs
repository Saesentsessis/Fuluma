using NUnit.Framework;
using Saesentsessis.Fuluma.Editor.Lookup;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The Inspector's light profile previews (<see cref="LightProfilePreview"/>): a small CPU bake of the slice, cached
	/// until the profile changes, and a Raw Table profile's own texture. Needs no graphics device.
	/// </summary>
	public class LightProfilePreviewTests
	{
		private LightProfile _profile;

		[SetUp]
		public void SetUp() => _profile = ScriptableObject.CreateInstance<LightProfile>();

		[TearDown]
		public void TearDown()
		{
			LightProfilePreview.Clear();
			Object.DestroyImmediate(_profile);
		}

		private static PointLightChordModel Model(float anisotropy) => new(anisotropy, DistanceFalloff.RangeScaled, LampGlare.None);

		[Test]
		public void Preview_HasTheTablesShape_AndSpansBlackToWhite()
		{
			var preview = LightProfilePreview.Get(new PointLightChordSlice(Model(0.5f), null));

			Assert.AreEqual(LightProfilePreview.Columns, preview.width);
			Assert.AreEqual(LightProfilePreview.Rows, preview.height);
			Assert.AreEqual(2 * preview.height, preview.width, "The table's 2:1 shape.");

			var pixels = preview.GetPixels32();
			var darkest = 255;
			var brightest = 0;
			foreach (var pixel in pixels)
			{
				darkest = math.min(darkest, pixel.r);
				brightest = math.max(brightest, pixel.r);
			}

			Assert.AreEqual(0, darkest, "Q starts at 0 on the left (no angle covered yet).");
			Assert.AreEqual(255, brightest, "Normalized to its brightest value.");
		}

		[Test]
		public void Preview_IsCached_UntilTheProfileChanges()
		{
			_profile.Anisotropy = 0.3f;
			var first = LightProfilePreview.Get(new PointLightChordSlice(Model(_profile.Anisotropy), _profile));
			Assert.AreSame(first, LightProfilePreview.Get(new PointLightChordSlice(Model(_profile.Anisotropy), _profile)));

			_profile.Source = LightProfileSource.Curve;
			_profile.RadialProfile = AnimationCurve.Linear(0f, 1f, 1f, 1f);
			var changed = LightProfilePreview.Get(new PointLightChordSlice(Model(_profile.Anisotropy), _profile));

			Assert.AreNotSame(first, changed, "A new version bakes a new preview.");
			CollectionAssert.AreNotEqual(first.GetPixels32(), changed.GetPixels32(), "A flat curve looks different from the window.");
		}

		[Test]
		public void RawTableProfile_PreviewsItsOwnTexture_OrTheModelWithoutOne()
		{
			var raw = new Texture2D(8, 4);
			try
			{
				_profile.Source = LightProfileSource.RawTable;
				Assert.AreEqual(LightProfilePreview.Columns,
					LightProfilePreview.Get(new PointLightChordSlice(Model(0f), _profile)).width, "No texture: the model's bake.");

				_profile.RawTable = raw;
				Assert.AreSame(raw, LightProfilePreview.Get(new PointLightChordSlice(Model(0f), _profile)));
			}
			finally
			{
				Object.DestroyImmediate(raw);
			}
		}
	}
}
