using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// What the setters added after 0.3.1 cost: components (<see cref="FakePointLight.Data"/>,
	/// <see cref="FakeLightComponent.Profile"/>, linked point lights), light profile assets and the render feature's new
	/// settings. Each setting is timed twice: the call alone, and the next frame after it (where the deferred work lands:
	/// pass rebuilds, lookup table rebakes, uploads) against a frame without a change. Runs only with <c>FULUMA_BENCHMARK</c>
	/// set.
	/// </summary>
	/// <remarks>
	/// The scene: <see cref="PointLights"/> point lights and <see cref="SpotLights"/> spot lights in front of the camera,
	/// a third of the point lights with a Model profile, a third with a two-color profile, the spot lights with a spot light
	/// profile. A frame is <c>Camera.Render</c> plus a 1-pixel readback (the wait for the GPU), so GPU bakes count.
	/// </remarks>
	public class SettingChangeBenchmarks
	{
		private const int PointLights = 1024;
		private const int SpotLights = 1024;
		private const int Components = 1024;
		private const int Runs = 15;

		private static void RequireBenchmark()
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FULUMA_BENCHMARK")))
				Assert.Ignore("Set FULUMA_BENCHMARK=1 to run the benchmark.");
		}

		/// <summary>
		/// Milliseconds since <paramref name="start"/> (a <see cref="Stopwatch.GetTimestamp"/> value).
		/// </summary>
		private static double Milliseconds(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

		private static double Median(double[] values, int skip = 0)
		{
			var sorted = new double[values.Length - skip];
			Array.Copy(values, skip, sorted, 0, sorted.Length);
			Array.Sort(sorted);
			return sorted[sorted.Length / 2];
		}

		private readonly List<Object> _created = new();
		private readonly List<LightHandle> _handles = new();
		private RenderScene _scene;
		private LightProfile _pointProfile;
		private LightProfile _coloredProfile;
		private SpotLightProfile _spotProfile;
		private bool _tracedHolders;

		/// <summary>
		/// The test assembly traces every GPU mirror holder with its creation stack (<see cref="MirrorHolderTracing"/>,
		/// ~0.7 ms per pass), which a rebuild outside the tests never pays: off while measuring.
		/// </summary>
		[SetUp]
		public void SetUp()
		{
			_tracedHolders = LightGpuMirror.TraceHoldersForTests;
			LightGpuMirror.TraceHoldersForTests = false;
		}

		[TearDown]
		public void TearDown()
		{
			LightGpuMirror.TraceHoldersForTests = _tracedHolders;
			if (_scene != null)
			{
				foreach (var handle in _handles)
					_scene.Feature.Store.Remove(handle);

				_scene.Dispose();
				_scene = null;
			}

			_handles.Clear();
			for (var i = _created.Count - 1; i >= 0; i--)
			{
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);
			}

			_created.Clear();
		}

		/// <summary>
		/// Every new setter, call and next frame, printed as one table.
		/// </summary>
		[Test]
		public void Benchmark_SettersAndTheirNextFrame()
		{
			RequireBenchmark();
			_scene = new RenderScene(1, 256);
			_scene.SetCamera(Vector3.zero, Vector3.forward);
			_scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.6f, DistanceFalloff.RangeScaled, LampGlare.None);
			var feature = _scene.Feature;
			var store = feature.Store;
			CreateProfiles();
			AddLights(store);

			// Warm-up: tables, slices, variants.
			for (var i = 0; i < 3; i++)
				_scene.RenderFrameAndWait();

			TestContext.WriteLine($"BENCHMARK setters, {SystemInfo.processorType}, {SystemInfo.graphicsDeviceName} " +
			                      $"({SystemInfo.graphicsDeviceType}), {PointLights} point + {SpotLights} spot lights, " +
			                      $"256 x 256, lookup baking {feature.LookupTableBaking}");
			TestContext.WriteLine($"{"Setting",-72} {"call us",10} {"frame ms",9} {"extra ms",9} {"p10",9} {"p90",9} {"first",9}");
			TestContext.WriteLine($"(component rows: the call per component, the frame after all {Components} changed; extra = next frame minus a frame without a change, median of {Runs} runs, p10 / p90; first = the extra of the very first change, before any table or variant it needs exists)");
			UpdateBaseline();

			MeasureComponents(store);
			MeasureProfileAssets();
			MeasureFeature(feature);
		}

		private void MeasureComponents(LightStore store)
		{
			var points = new FakePointLight[Components];
			var spots = new FakeSpotLight[Components];
			var linked = new Light[Components];
			for (var i = 0; i < Components; i++)
			{
				points[i] = AddComponent<FakePointLight>($"Point {i}", new Vector3(i % 32 - 16f, i / 32 % 32 - 16f, 25f), store);
				spots[i] = AddComponent<FakeSpotLight>($"Spot {i}", new Vector3(i % 32 - 16f, i / 32 % 32 - 16f, 30f), store);

				var go = Track(new GameObject($"Linked {i}") { hideFlags = HideFlags.HideAndDontSave });
				go.SetActive(false);
				go.transform.position = new Vector3(i % 32 - 16f, i / 32 % 32 - 16f, 35f);
				linked[i] = go.AddComponent<Light>();
				linked[i].type = LightType.Point;
				linked[i].range = 3f;
				go.AddComponent<LinkedFakeLight>().OverrideStore = store;
				go.SetActive(true);
			}

			LinkedFakeLightSystem.PollAll();
			UpdateBaseline();

			var pointData = PointLightData.Default;
			Measure($"FakePointLight.Data ({Components})", run =>
			{
				pointData.Range = 3f + 0.01f * run;
				for (var i = 0; i < Components; i++)
					points[i].Data = pointData;
			}, Components);
			Measure($"FakeLightComponent.Profile (point, {Components}, between two held profiles)", run =>
			{
				var profile = run % 2 == 0 ? _pointProfile : _coloredProfile;
				for (var i = 0; i < Components; i++)
					points[i].Profile = profile;
			}, Components);
			Measure($"FakeLightComponent.Profile (spot, {Components}, held profile and none)", run =>
			{
				var profile = run % 2 == 0 ? _spotProfile : null;
				for (var i = 0; i < Components; i++)
					spots[i].Profile = profile;
			}, Components);
			Measure($"Linked point Light.range changed ({Components}), then PollAll", run =>
			{
				for (var i = 0; i < Components; i++)
					linked[i].range = 3f + 0.01f * run;

				LinkedFakeLightSystem.PollAll();
			}, Components);
			Measure($"LinkedFakeLight on a point Light enabled ({Components})", run =>
			{
				var enabled = run % 2 == 1;
				for (var i = 0; i < Components; i++)
					linked[i].GetComponent<LinkedFakeLight>().enabled = enabled;
			}, Components);
			Measure($"FakePointLight enabled / disabled ({Components})", run =>
			{
				var enabled = run % 2 == 1;
				for (var i = 0; i < Components; i++)
					points[i].enabled = enabled;
			}, Components);

			for (var i = 0; i < Components; i++)
			{
				Object.DestroyImmediate(points[i].gameObject);
				Object.DestroyImmediate(spots[i].gameObject);
				Object.DestroyImmediate(linked[i].gameObject);
			}

			UpdateBaseline();
		}

		private void MeasureProfileAssets()
		{
			var curves = new[] { new AnimationCurve(new Keyframe(0f, 1f), new Keyframe(1f, 0f)), AnimationCurve.EaseInOut(0f, 1f, 1f, 0f) };
			Measure("LightProfile.Anisotropy (a new value each time: rebake)", run => _pointProfile.Anisotropy = 0.3f + 0.001f * run);
			Measure("LightProfile.Source (Model / Curve)", run => _pointProfile.Source = run % 2 == 0 ? LightProfileSource.Curve : LightProfileSource.Model);
			_pointProfile.Source = LightProfileSource.Curve;
			Measure("LightProfile.RadialProfile (Curve source)", run => _pointProfile.RadialProfile = curves[run % 2]);
			Measure("LightProfile.MarkChanged (Curve source)", _ => _pointProfile.MarkChanged());
			_pointProfile.Source = LightProfileSource.Model;
			Measure("LightProfile.ColorMode (None / TwoColorGradient)",
				run => _coloredProfile.ColorMode = run % 2 == 0 ? LightProfileColorMode.None : LightProfileColorMode.TwoColorGradient);
			_coloredProfile.ColorMode = LightProfileColorMode.TwoColorGradient;
			Measure("LightProfile.CoreColor", run => _coloredProfile.CoreColor = run % 2 == 0 ? Color.red : Color.yellow);
			Measure("LightProfile.EdgeColor", run => _coloredProfile.EdgeColor = run % 2 == 0 ? Color.blue : Color.cyan);
			Measure("LightProfile.ColorBlend (rebakes the colored slice)", run => _coloredProfile.ColorBlend = curves[run % 2]);
			Measure("SpotLightProfile.AngularProfile (refits its rows)", run => _spotProfile.AngularProfile = curves[run % 2]);
		}

		private void MeasureFeature(FulumaRenderFeature feature)
		{
			var restore = new List<Action>();
			try
			{
				void Toggle(string name, Func<bool> get, Action<bool> set)
				{
					var original = get();
					restore.Add(() => set(original));
					Measure(name, run => set(run % 2 == 0 ? original == false : original));
				}

				Toggle("UsePointLightLookupTable", () => feature.UsePointLightLookupTable, v => feature.UsePointLightLookupTable = v);
				Toggle("UsePointLightProfiles", () => feature.UsePointLightProfiles, v => feature.UsePointLightProfiles = v);
				Toggle("UsePointLightProfileColors", () => feature.UsePointLightProfileColors, v => feature.UsePointLightProfileColors = v);
				Toggle("UsePointLightLods", () => feature.UsePointLightLods, v => feature.UsePointLightLods = v);
				Toggle("UseSpotLightLookupTable", () => feature.UseSpotLightLookupTable, v => feature.UseSpotLightLookupTable = v);
				Toggle("UseSpotLightProfiles", () => feature.UseSpotLightProfiles, v => feature.UseSpotLightProfiles = v);
				Toggle("UseSpotLightProfileColors", () => feature.UseSpotLightProfileColors, v => feature.UseSpotLightProfileColors = v);

				var rows = feature.LookupTableRows;
				restore.Add(() => feature.LookupTableRows = rows);
				Measure("LookupTableRows (128 / 64: new tables, every slice rebaked)", run => feature.LookupTableRows = run % 2 == 0 ? 64 : 128);
				feature.LookupTableRows = rows;

				var accuracy = feature.LookupTableAccuracy;
				restore.Add(() => feature.LookupTableAccuracy = accuracy);
				Measure("LookupTableAccuracy (Sqrt / Accurate columns)", run => feature.LookupTableAccuracy =
					run % 2 == 0 ? PointLightLookupAccuracy.AccurateChordColumns : PointLightLookupAccuracy.SqrtChordColumns);
				feature.LookupTableAccuracy = accuracy;

				var baking = feature.LookupTableBaking;
				restore.Add(() => feature.LookupTableBaking = baking);
				Measure("LookupTableBaking (PreferGpuCompute / Cpu)", run => feature.LookupTableBaking =
					run % 2 == 0 ? LookupTableBaking.Cpu : LookupTableBaking.PreferGpuCompute);
				feature.LookupTableBaking = baking;

				var delay = feature.LookupTableReleaseDelay;
				restore.Add(() => feature.LookupTableReleaseDelay = delay);
				Measure("LookupTableReleaseDelay", run => feature.LookupTableReleaseDelay = run % 2 == 0 ? delay + 1f : delay);

				var strategy = feature.LookupTableStrategy;
				restore.Add(() => feature.LookupTableStrategy = strategy);
				Measure("LookupTableStrategy (FewerRebuilds / LeastMemory)", run => feature.LookupTableStrategy =
					run % 2 == 0 ? LookupTableStrategy.LeastMemory : LookupTableStrategy.FewerRebuilds);
				feature.LookupTableStrategy = strategy;

				var maxPointLights = feature.MaxPointLights;
				restore.Add(() => feature.MaxPointLights = maxPointLights);
				Measure("MaxPointLights", run => feature.MaxPointLights = run % 2 == 0 ? maxPointLights - 1 : maxPointLights);

				var descriptor = feature.PointLightDescriptor;
				var other = Track(ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>());
				other.hideFlags = HideFlags.HideAndDontSave;
				restore.Add(() => feature.PointLightDescriptor = descriptor);
				Measure("PointLightDescriptor (rebuilds the passes)", run => feature.PointLightDescriptor = run % 2 == 0 ? other : descriptor);
				feature.PointLightDescriptor = descriptor;
				_scene.RenderFrameAndWait();

				Measure("ReleaseUnusedLookupSlices", _ => feature.ReleaseUnusedLookupSlices());

				// The Inspector's way (a SerializedObject edit runs OnValidate): applied in place, or a rebuild.
				var intensity = feature.LightIntensity;
				restore.Add(() => feature.LightIntensity = intensity);
				Measure("Inspector edit: Light Intensity (applied in place)", run => EditInspector(feature, "lightIntensity",
					p => p.floatValue = run % 2 == 0 ? intensity * 1.5f : intensity));
				var largeSize = feature.LargeLightScreenSize;
				restore.Add(() => feature.LargeLightScreenSize = largeSize);
				Measure("Inspector edit: Large Light Screen Size (applied in place)", run => EditInspector(feature, "largeLightScreenSize",
					p => p.floatValue = run % 2 == 0 ? largeSize * 0.5f + 0.05f : largeSize));
				var bufferType = feature.GpuBufferType;
				var otherBufferType = bufferType == GpuBufferType.PreferStructured ? GpuBufferType.Auto : GpuBufferType.PreferStructured;
				restore.Add(() => feature.GpuBufferType = bufferType);
				Measure("Inspector edit: GPU Buffer Type (rebuilds the passes)", run => EditInspector(feature, "gpuBufferType",
					p => p.intValue = (int)(run % 2 == 0 ? otherBufferType : bufferType)));
				UnityEditor.EditorUtility.ClearDirty(feature);
			}
			finally
			{
				for (var i = restore.Count - 1; i >= 0; i--)
					restore[i]();

				_scene.RenderFrameAndWait();
			}
		}

		/// <summary>
		/// Per run: a frame without a change, then <paramref name="change"/> (timed alone), then the frame right after it; the
		/// extra is the median of the per-run differences of the two frames, so drifting GPU clocks cancel. Run numbers
		/// alternate, so toggles go both ways; the first two runs are warm-ups (a first variant or table size).
		/// </summary>
		private void Measure(string name, Action<int> change, int items = 1)
		{
			const int warmUp = 2;
			var calls = new double[Runs];
			var frames = new double[Runs];
			var extras = new double[Runs];
			var firstExtra = 0.0;
			for (var run = -warmUp; run < Runs; run++)
			{
				_scene.RenderFrameAndWait();
				var start = Stopwatch.GetTimestamp();
				_scene.RenderFrameAndWait();
				var unchanged = Milliseconds(start);

				start = Stopwatch.GetTimestamp();
				change(run + warmUp);
				var call = Milliseconds(start) * 1000.0;

				start = Stopwatch.GetTimestamp();
				_scene.RenderFrameAndWait();
				var frame = Milliseconds(start);
				if (run == -warmUp)
					firstExtra = frame - unchanged;

				if (run < 0)
					continue;

				calls[run] = call / items;
				frames[run] = frame;
				extras[run] = frame - unchanged;
			}

			TestContext.WriteLine(FormattableString.Invariant(
				$"{name,-72} {Median(calls),10:F2} {Median(frames),9:F3} {Median(extras),9:F3} {Percentile(extras, 0.1),9:F3} {Percentile(extras, 0.9),9:F3} {firstExtra,9:F3}"));
		}

		private static double Percentile(double[] values, double fraction)
		{
			var sorted = (double[])values.Clone();
			Array.Sort(sorted);
			return sorted[(int)math.round(fraction * (sorted.Length - 1))];
		}

		private void UpdateBaseline()
		{
			var frames = new double[Runs];
			_scene.RenderFrameAndWait();
			for (var run = 0; run < frames.Length; run++)
			{
				var start = Stopwatch.GetTimestamp();
				_scene.RenderFrameAndWait();
				frames[run] = Milliseconds(start);
			}

			TestContext.WriteLine(FormattableString.Invariant($"{"(frame without a change)",-72} {"",10} {Median(frames),9:F3}"));
		}

		private static void EditInspector(FulumaRenderFeature feature, string field, Action<UnityEditor.SerializedProperty> edit)
		{
			var serialized = new UnityEditor.SerializedObject(feature);
			edit(serialized.FindProperty(field));
			serialized.ApplyModifiedPropertiesWithoutUndo();

			// The replaced passes of a rebuild are disposed on the next Editor update: run it now.
			var calls = UnityEditor.EditorApplication.delayCall;
			UnityEditor.EditorApplication.delayCall = null;
			calls?.Invoke();
		}

		private void CreateProfiles()
		{
			_pointProfile = Track(ScriptableObject.CreateInstance<LightProfile>());
			_pointProfile.hideFlags = HideFlags.HideAndDontSave;
			_pointProfile.Anisotropy = 0.3f;

			_coloredProfile = Track(ScriptableObject.CreateInstance<LightProfile>());
			_coloredProfile.hideFlags = HideFlags.HideAndDontSave;
			_coloredProfile.Anisotropy = 0.5f;
			_coloredProfile.ColorMode = LightProfileColorMode.TwoColorGradient;

			_spotProfile = Track(ScriptableObject.CreateInstance<SpotLightProfile>());
			_spotProfile.hideFlags = HideFlags.HideAndDontSave;
			_spotProfile.Anisotropy = 0.4f;
		}

		private void AddLights(LightStore store)
		{
			var random = new Random(5);
			var point = PointLightData.Default;
			point.Range = 2f;
			for (var i = 0; i < PointLights; i++)
			{
				var position = new Vector3((float)random.NextDouble() * 30f - 15f, (float)random.NextDouble() * 30f - 15f,
					10f + (float)random.NextDouble() * 30f);
				var handle = store.AddPointLight(position, point);
				_handles.Add(handle);
				if (i % 3 == 1)
					store.SetProfile(handle, _pointProfile);
				else if (i % 3 == 2)
					store.SetProfile(handle, _coloredProfile);
			}

			var spot = TestData.Spot(4f);
			for (var i = 0; i < SpotLights; i++)
			{
				var placement = new Placement
				{
					Position = new Vector3((float)random.NextDouble() * 30f - 15f, (float)random.NextDouble() * 30f - 15f,
						10f + (float)random.NextDouble() * 30f),
					Rotation = Quaternion.Euler((float)random.NextDouble() * 360f, (float)random.NextDouble() * 360f, 0f)
				};
				var handle = store.AddSpotLight(placement, spot);
				_handles.Add(handle);
				if (i % 2 == 1)
					store.SetProfile(handle, _spotProfile);
			}
		}

		private T AddComponent<T>(string name, Vector3 position, LightStore store) where T : FakeLightComponent
		{
			var go = Track(new GameObject(name) { hideFlags = HideFlags.HideAndDontSave });
			go.SetActive(false);
			go.transform.position = position;
			var component = go.AddComponent<T>();
			component.OverrideStore = store;
			go.SetActive(true);
			return component;
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}
