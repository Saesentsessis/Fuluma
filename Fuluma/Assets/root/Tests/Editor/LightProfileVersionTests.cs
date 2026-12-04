using System.Reflection;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// A light profile's versions per kind of input: an edit rebakes only the slices built from what changed. A table slice
	/// rebakes when its <see cref="PointLightChordSlice"/> descriptor changes, so the descriptors are what these tests compare;
	/// colors are in no descriptor (the passes read them every frame).
	/// </summary>
	public class LightProfileVersionTests
	{
		private static readonly PointLightChordModel Model = new(0.3f, DistanceFalloff.RangeScaled, LampGlare.None);

		private LightProfile _profile;

		[SetUp]
		public void SetUp()
		{
			_profile = ScriptableObject.CreateInstance<SpotLightProfile>();
			_profile.ColorMode = LightProfileColorMode.TwoColorGradient;
			Validate(_profile);
		}

		[TearDown]
		public void TearDown() => Object.DestroyImmediate(_profile);

		/// <summary>
		/// What the Inspector does: write a serialized field, then OnValidate (called directly: whether
		/// ApplyModifiedProperties calls it depends on the context; a second call changes nothing).
		/// </summary>
		private static void Edit(Object target, string property, System.Action<SerializedProperty> write)
		{
			using var serialized = new SerializedObject(target);
			write(serialized.FindProperty(property));
			serialized.ApplyModifiedPropertiesWithoutUndo();
			Validate(target);
		}

		private static void Validate(Object target)
		{
			for (var type = target.GetType(); type != null; type = type.BaseType)
			{
				var method = type.GetMethod("OnValidate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
				if (method == null)
					continue;

				method.Invoke(target, null);
				return;
			}
		}

		private (PointLightChordSlice chord, PointLightChordSlice gradient, int color, int angular) Snapshot()
			=> (new PointLightChordSlice(Model, _profile), new PointLightChordSlice(Model, _profile, gradient: true), _profile.ColorVersion,
				((SpotLightProfile)_profile).AngularVersion);

		[Test]
		public void InspectorColorEdit_RebakesNoSlice()
		{
			var before = Snapshot();
			Edit(_profile, "coreColor", property => property.colorValue = new Color(1f, 0.2f, 0.1f));
			Edit(_profile, "edgeColor", property => property.colorValue = new Color(0.1f, 0.3f, 1f));
			var after = Snapshot();

			Assert.AreEqual(before.chord, after.chord, "The chord slice rebaked.");
			Assert.AreEqual(before.gradient, after.gradient, "The gradient slice rebaked.");
			Assert.AreNotEqual(before.color, after.color, "The colors' version didn't change.");
			Assert.AreEqual(before.angular, after.angular, "The angular rows were refitted.");
		}

		[Test]
		public void ColorSetters_RebakeNoSlice()
		{
			var before = Snapshot();
			_profile.CoreColor = Color.red;
			_profile.EdgeColor = Color.blue;
			_profile.ColorMode = LightProfileColorMode.None;
			var after = Snapshot();

			Assert.AreEqual(before.chord, after.chord);
			Assert.AreEqual(before.gradient, after.gradient);
			Assert.AreEqual(before.color + 3, after.color);
		}

		[Test]
		public void InspectorBlendEdit_RebakesTheGradientSliceOnly()
		{
			var before = Snapshot();
			// In place, as the curve editor does.
			Edit(_profile, "colorBlend", property =>
			{
				var curve = property.animationCurveValue;
				var key = curve[1];
				key.value = 0.5f;
				curve.MoveKey(1, key);
				property.animationCurveValue = curve;
			});
			var after = Snapshot();

			Assert.AreEqual(before.chord, after.chord, "The chord slice rebaked.");
			Assert.AreNotEqual(before.gradient, after.gradient, "The gradient slice didn't rebake.");
			Assert.AreEqual(before.color, after.color);
		}

		[Test]
		public void InspectorAnisotropyEdit_RebakesBothSlices()
		{
			var before = Snapshot();
			Edit(_profile, "anisotropy", property => property.floatValue = 0.6f);
			var after = Snapshot();

			Assert.AreNotEqual(before.chord, after.chord);
			Assert.AreNotEqual(before.gradient, after.gradient);
			Assert.AreEqual(before.color, after.color);
			Assert.AreEqual(before.angular, after.angular);
		}

		[Test]
		public void InspectorAngularEdit_RefitsTheAngularRowsOnly()
		{
			var before = Snapshot();
			Edit(_profile, "angularProfile", property => property.animationCurveValue = AnimationCurve.Linear(0f, 1f, 1f, 0f));
			var after = Snapshot();

			Assert.AreEqual(before.chord, after.chord);
			Assert.AreEqual(before.gradient, after.gradient);
			Assert.AreEqual(before.color, after.color);
			Assert.AreNotEqual(before.angular, after.angular);
		}

		[Test]
		public void MarkChanged_RebakesBothSlices()
		{
			var before = Snapshot();
			_profile.MarkChanged();
			var after = Snapshot();

			Assert.AreNotEqual(before.chord, after.chord);
			Assert.AreNotEqual(before.gradient, after.gradient);
		}
	}
}
