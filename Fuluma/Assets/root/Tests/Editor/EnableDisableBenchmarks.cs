using System;
using System.Diagnostics;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Core.Lifecycle;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Tests;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Where a fake light component's enable and disable spend their time: each step alone (Unity's own toggle, reading
	/// the Transform, the store's add and remove, clip box references, the lifecycle registry, clip box user lists), then
	/// the whole component, per light, for many lights. Runs only with <c>FULUMA_BENCHMARK</c> set.
	/// </summary>
	public class EnableDisableBenchmarks
	{
		private const string BenchmarkVariable = "FULUMA_BENCHMARK";
		private const int Rounds = 9;

		private static double Median(double[] values)
		{
			Array.Sort(values);
			return values[values.Length / 2];
		}

		/// <summary>
		/// Median microseconds per light of <paramref name="step"/> (one pass over <paramref name="count"/> lights), with
		/// <paramref name="undo"/> run untimed between rounds.
		/// </summary>
		private static double PerLight(int count, Action step, Action undo)
		{
			step();
			undo();

			var samples = new double[Rounds];
			for (var round = 0; round < Rounds; round++)
			{
				var watch = Stopwatch.StartNew();
				step();
				samples[round] = watch.ElapsedTicks * 1e6 / Stopwatch.Frequency / count;
				undo();
			}

			return Median(samples);
		}

		private static void Report(int count, string name, double microseconds)
			=> TestContext.WriteLine($"STEP {count} {name}: {microseconds:F3} us per light");

		[TestCase(4000)]
		public void Benchmark_EnableDisableBreakdown(int count)
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(BenchmarkVariable)))
				Assert.Ignore($"Set {BenchmarkVariable}=1 to run the benchmark.");

			var store = ScriptableObject.CreateInstance<LightStore>();
			var objects = new GameObject[count + 1];
			var lights = new FakeSpotLight[count];
			var empties = new EmptyBenchmarkBehaviour[count];
			var transforms = new Transform[count];
			var handles = new LightHandle[count];
			var placements = new Placement[count];
			try
			{
				var boxObject = objects[count] = new GameObject("Box") { hideFlags = HideFlags.HideAndDontSave };
				boxObject.SetActive(false);
				var box = boxObject.AddComponent<FakeLightClipBox>();
				box.OverrideStore = store;
				boxObject.SetActive(true);

				for (var i = 0; i < count; i++)
				{
					objects[i] = new GameObject($"Light {i}") { hideFlags = HideFlags.HideAndDontSave };
					objects[i].transform.SetPositionAndRotation(new Vector3(i % 64, i / 64 % 64, i / 4096), Quaternion.Euler(i, 2 * i, 0f));
					objects[i].SetActive(false);
					lights[i] = objects[i].AddComponent<FakeSpotLight>();
					lights[i].OverrideStore = store;
					lights[i].enabled = false;
					empties[i] = objects[i].AddComponent<EmptyBenchmarkBehaviour>();
					empties[i].enabled = false;
					transforms[i] = objects[i].transform;
					objects[i].SetActive(true);
				}

				var data = SpotLightData.Default;

				// Unity's own cost of toggling a component (native call, OnEnable/OnDisable dispatch).
				Report(count, "Unity toggle, enable (empty component)", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						empties[i].enabled = true;
				}, () =>
				{
					for (var i = 0; i < count; i++)
						empties[i].enabled = false;
				}));
				Report(count, "Unity toggle, disable (empty component)", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						empties[i].enabled = false;
				}, () =>
				{
					for (var i = 0; i < count; i++)
						empties[i].enabled = true;
				}));

				// Component getters the registration reads.
				Report(count, "isActiveAndEnabled + transform", PerLight(count, () =>
				{
					var any = false;
					for (var i = 0; i < count; i++)
						any |= lights[i].isActiveAndEnabled && lights[i].transform != null;
					GC.KeepAlive(any);
				}, () => { }));

				Report(count, "Placement.From(transform)", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						placements[i] = Placement.From(transforms[i]);
				}, () => { }));

				// The store alone.
				Report(count, "store AddSpotLight(placement)", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						handles[i] = store.AddSpotLight(placements[i], data);
				}, () =>
				{
					for (var i = 0; i < count; i++)
						store.Remove(handles[i]);
				}));

				for (var i = 0; i < count; i++)
					handles[i] = store.AddSpotLight(placements[i], data);

				Report(count, "store Remove (first added first)", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						store.Remove(handles[i]);
				}, () =>
				{
					for (var i = 0; i < count; i++)
						handles[i] = store.AddSpotLight(placements[i], data);
				}));

				var noBoxes = ClipBoxSlots.None;
				var oneBox = new ClipBoxSlots(new ClipBoxSlot(box, ClipBoxRole.Keep));
				Report(count, "store SetClipBoxes(slots), no boxes", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						store.SetClipBoxes(handles[i], noBoxes);
				}, () => { }));
				Report(count, "store SetClipBoxes(slots), one box", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						store.SetClipBoxes(handles[i], oneBox);
				}, () =>
				{
					for (var i = 0; i < count; i++)
						store.SetClipBoxes(handles[i], noBoxes);
				}));

				for (var i = 0; i < count; i++)
					store.Remove(handles[i]);

				// The lifecycle registry (the lights are disabled, so not in it).
				Report(count, "lifecycle AddClient", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						FulumaLifecycle.AddClient(lights[i]);
				}, () =>
				{
					for (var i = 0; i < count; i++)
						FulumaLifecycle.RemoveClient(lights[i]);
				}));
				Report(count, "lifecycle RemoveClient", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
						FulumaLifecycle.RemoveClient(lights[i]);
				}, () =>
				{
					for (var i = 0; i < count; i++)
						FulumaLifecycle.AddClient(lights[i]);
				}));

				// Clip box user lists: a light ID, then an entry in the box's list.
				var ids = new int[count];
				var versions = new int[count];
				var indices = new int[count];
				Report(count, "box user: light ID + AddUser", PerLight(count, () =>
				{
					for (var i = 0; i < count; i++)
					{
						ids[i] = ClipBoxUsers.AddLight(lights[i], out versions[i]);
						indices[i] = box.AddUser(ClipBoxUsers.Entry(ids[i], 0));
					}
				}, () =>
				{
					for (var i = count - 1; i >= 0; i--)
					{
						box.RemoveUser(indices[i]);
						ClipBoxUsers.RemoveLight(ids[i], versions[i]);
					}
				}));

				// Whole components.
				foreach (var withBox in new[] { false, true })
				{
					var slots = withBox ? oneBox : noBoxes;
					for (var i = 0; i < count; i++)
						lights[i].ClipBoxes = slots;

					var name = withBox ? "one shared box" : "no box";

					Report(count, $"FakeSpotLight enable, {name}", PerLight(count, () =>
					{
						for (var i = 0; i < count; i++)
							lights[i].enabled = true;
					}, () =>
					{
						for (var i = 0; i < count; i++)
							lights[i].enabled = false;
					}));
					Report(count, $"FakeSpotLight disable, {name}", PerLight(count, () =>
					{
						for (var i = 0; i < count; i++)
							lights[i].enabled = false;
					}, () =>
					{
						for (var i = 0; i < count; i++)
							lights[i].enabled = true;
					}));
				}
			}
			finally
			{
				foreach (var go in objects)
				{
					if (go != null)
						Object.DestroyImmediate(go);
				}

				Object.DestroyImmediate(store);
			}
		}
	}
}
