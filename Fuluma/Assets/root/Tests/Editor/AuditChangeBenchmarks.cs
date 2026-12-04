using System;
using System.Diagnostics;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Time and managed allocations of the operations the audit fixes touched (proxy mesh builds, the chord table
	/// holder's per-frame calls and raw table CPU bake, component enable/disable with clip boxes and linked lights).
	/// Uses only API present before and after, so the same file runs on both. Runs only with <c>FULUMA_BENCHMARK</c> set.
	/// </summary>
	public class AuditChangeBenchmarks
	{
		private const string BenchmarkVariable = "FULUMA_BENCHMARK";

		private static void RequireBenchmark()
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(BenchmarkVariable)))
				Assert.Ignore($"Set {BenchmarkVariable}=1 to run the benchmark.");
		}

		private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

		private static double Median(double[] values)
		{
			Array.Sort(values);
			return values[values.Length / 2];
		}

		/// <summary>
		/// Median time of one call (ms) over <paramref name="rounds"/> rounds of <paramref name="calls"/> calls, and the
		/// managed bytes one call allocates (from a separate warm round).
		/// </summary>
		private static (double ms, double bytes) Time(Action action, int calls, int rounds = 15)
		{
			for (var i = 0; i < calls; i++)
				action();

			var bytes = Allocated(() =>
			{
				for (var i = 0; i < calls; i++)
					action();
			}) / (double)calls;
			var samples = new double[rounds];
			for (var round = 0; round < rounds; round++)
			{
				var watch = Stopwatch.StartNew();
				for (var i = 0; i < calls; i++)
					action();

				samples[round] = Ms(watch.ElapsedTicks) / calls;
			}

			return (Median(samples), bytes);
		}

		/// <summary>
		/// Managed bytes <paramref name="action"/> allocates: the heap's growth across it after a full collection (Mono has
		/// no per-thread allocation counter: <c>GC.GetAllocatedBytesForCurrentThread</c> reads 0). A collection during the
		/// action shrinks the heap, so the smallest non-negative growth of five tries is kept.
		/// </summary>
		private static long Allocated(Action action, Action reset = null)
		{
			var best = long.MaxValue;
			for (var attempt = 0; attempt < 5; attempt++)
			{
				reset?.Invoke();
				GC.Collect();
				GC.WaitForPendingFinalizers();
				GC.Collect();
				var before = GC.GetTotalMemory(false);
				action();
				var growth = GC.GetTotalMemory(false) - before;
				if (growth >= 0)
					best = Math.Min(best, growth);
			}

			return best == long.MaxValue ? -1 : best;
		}

		private static void Report(string name, (double ms, double bytes) result)
			=> TestContext.WriteLine($"BENCH {name}: {result.ms * 1000.0:F3} us/call, {result.bytes:F0} B managed/call");

		private static long Heap()
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
			GC.Collect();
			return GC.GetTotalMemory(true);
		}

		[Test]
		public void Benchmark_ProxyMeshBuilds()
		{
			RequireBenchmark();
			var spotData = SpotLightProxyArrayData.CreateDefault(Allocator.Persistent);
			var pointData = PointLightProxyArrayData.CreateDefault(Allocator.Persistent);
			try
			{
				Report("spot CreateLods (built-in)", Time(() => Object.DestroyImmediate(SpotLightProxyMeshBuilder.CreateLods(spotData).Mesh), 50));
				Report("point CreateLods (built-in)", Time(() => Object.DestroyImmediate(PointLightProxyMeshBuilder.CreateLods(pointData).Mesh), 50));
				Report("spot Create (LOD 0)", Time(() => Object.DestroyImmediate(SpotLightProxyMeshBuilder.Create(spotData, 0, out _)), 50));
				Report("point Create (LOD 0)", Time(() => Object.DestroyImmediate(PointLightProxyMeshBuilder.Create(pointData, 0, out _)), 50));

				var spot = SpotLightProxyMeshBuilder.CreateLods(spotData).Mesh;
				var point = PointLightProxyMeshBuilder.CreateLods(pointData).Mesh;
				foreach (var mesh in new[] { spot, point })
				{
					long indices = 0;
					for (var i = 0; i < mesh.subMeshCount; i++)
						indices += mesh.GetIndexCount(i);

					var indexBytes = mesh.indexFormat == UnityEngine.Rendering.IndexFormat.UInt16 ? 2 : 4;
					TestContext.WriteLine($"BENCH mesh {(mesh == spot ? "spot" : "point")}: {mesh.vertexCount} vertices x " +
					                      $"{mesh.GetVertexBufferStride(0)} B, {indices} indices x {indexBytes} B ({mesh.indexFormat}), " +
					                      $"attributes {mesh.vertexAttributeCount}, buffers {mesh.vertexCount * mesh.GetVertexBufferStride(0) + indices * indexBytes} B, " +
					                      $"runtime size {UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(mesh)} B");
					Object.DestroyImmediate(mesh);
				}
			}
			finally
			{
				spotData.Dispose();
				pointData.Dispose();
			}
		}

		/// <summary>
		/// Every fitted spot proxy shape, bit for bit, for many band layouts, and the time of each build: compares fit
		/// implementations (the output must not change).
		/// </summary>
		[Test]
		public void Benchmark_SpotProxyShapes()
		{
			RequireBenchmark();
			var layouts = new[]
			{
				new[] { 3 }, new[] { 4, 3 }, new[] { 5 }, new[] { 8, 6, 4 }, new[] { 13, 7, 5 }, new[] { 16, 12, 8, 4 },
				new[] { 24, 16, 9, 7, 4 }, new[] { 32, 24, 16, 8 }, new[] { 64, 48, 32, 16, 8, 4 }, new[] { 64, 64, 64, 64 },
				new[] { 128, 96, 64, 32, 16, 8, 4 }
			};

			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			try
			{
				void Dump(string name)
				{
					var lods = SpotLightProxyMeshBuilder.CreateLods(descriptor);
					var text = new System.Text.StringBuilder($"SHAPE {name}:");
					foreach (var shape in lods.Shapes)
						text.Append($" {math.asuint(shape.CosSegment):X8}/{math.asuint(shape.CapAnglePerWidened):X8}/{math.asuint(shape.MaxCapAngle):X8}");

					Object.DestroyImmediate(lods.Mesh);
					TestContext.WriteLine(text.ToString());
					Report($"spot CreateLods {name}", Time(() => Object.DestroyImmediate(SpotLightProxyMeshBuilder.CreateLods(descriptor).Mesh), 5, 7));
				}

				Dump("descriptor default");
				foreach (var bands in layouts)
				{
					descriptor.SetLods(new[] { new SpotLightProxyDescriptor(0f, bands) });
					Dump(string.Join(",", bands));
				}
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void Benchmark_ChordTableHolder()
		{
			RequireBenchmark();
			const int rows = 128;
			var slices = new PointLightChordSlice[4];
			for (var i = 0; i < slices.Length; i++)
				slices[i] = new PointLightChordSlice(ChordTableReference.Model(0.2f * i), null);

			var used = new[] { true, true, false, true };
			using (var holder = new PointLightChordTableHolder(null, null))
			{
				holder.Update(rows, slices, used, LookupTableBaking.Cpu);
				holder.BeforeCamera();

				// Per frame, nothing changed.
				Report("holder Update, unchanged (4 slices)", Time(() => holder.Update(rows, slices, used, LookupTableBaking.Cpu), 10000));
				Report("holder BeforeCamera, nothing pending", Time(() => holder.BeforeCamera(), 10000));
				Report("holder GpuBakePending (4 slices)", Time(() => _ = holder.GpuBakePending, 10000));
			}

			// Raw table bakes on the CPU: a profile edit (new version) rebakes its slice; Update runs the resample.
			foreach (var (format, width, height) in new[]
			         {
				         (GraphicsFormat.R32_SFloat, 256, 128), (GraphicsFormat.R32G32B32A32_SFloat, 256, 128),
				         (GraphicsFormat.R16_SFloat, 256, 128), (GraphicsFormat.R32_SFloat, 1024, 512)
			         })
			{
				var raw = new Texture2D(width, height, format, TextureCreationFlags.None);
				var profile = ScriptableObject.CreateInstance<LightProfile>();
				profile.Source = LightProfileSource.RawTable;
				profile.RawTable = raw;
				try
				{
					using var holder = new PointLightChordTableHolder(null, null);
					var rawSlices = new PointLightChordSlice[1];
					rawSlices[0] = new PointLightChordSlice(ChordTableReference.Model(0f), profile);
					var rawUsed = new[] { true };
					holder.Update(rows, rawSlices, rawUsed, LookupTableBaking.Cpu);
					holder.BeforeCamera();

					Report($"raw table CPU bake {format} {width}x{height} -> {rows} rows (Update)", Time(() =>
					{
						profile.MarkChanged();
						rawSlices[0] = new PointLightChordSlice(ChordTableReference.Model(0f), profile);
						holder.Update(rows, rawSlices, rawUsed, LookupTableBaking.Cpu);
					}, 5));
					holder.BeforeCamera();
				}
				finally
				{
					Object.DestroyImmediate(profile);
					Object.DestroyImmediate(raw);
				}
			}
		}

		[TestCase(1000)]
		[TestCase(4000)]
		public void Benchmark_ComponentsAndClipBoxes(int count)
		{
			RequireBenchmark();
			var store = ScriptableObject.CreateInstance<LightStore>();
			var objects = new GameObject[count + 1];
			var lights = new FakeSpotLight[count];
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
					objects[i].SetActive(false);
					lights[i] = objects[i].AddComponent<FakeSpotLight>();
					lights[i].OverrideStore = store;
					lights[i].enabled = false;
					objects[i].SetActive(true);
				}

				void Pass(string name, bool withBox, bool reverseDisable)
				{
					var slots = withBox ? new ClipBoxSlots(new ClipBoxSlot(box, ClipBoxRole.Keep)) : ClipBoxSlots.None;
					for (var i = 0; i < count; i++)
						lights[i].ClipBoxes = slots;

					var enable = new double[5];
					var disable = new double[5];
					long allocated = 0, disableAllocated = 0;
					for (var round = 0; round < enable.Length; round++)
					{
						var watch = Stopwatch.StartNew();
						for (var i = 0; i < count; i++)
							lights[i].enabled = true;

						enable[round] = Ms(watch.ElapsedTicks);

						watch.Restart();
						if (reverseDisable)
						{
							for (var i = count - 1; i >= 0; i--)
								lights[i].enabled = false;
						}
						else
						{
							for (var i = 0; i < count; i++)
								lights[i].enabled = false;
						}

						disable[round] = Ms(watch.ElapsedTicks);
					}

					// Allocations of one more enable/disable cycle, measured apart from the timing.
					void EnableAll()
					{
						for (var i = 0; i < count; i++)
							lights[i].enabled = true;
					}

					void DisableAll()
					{
						for (var i = 0; i < count; i++)
							lights[i].enabled = false;
					}

					allocated = Allocated(EnableAll, DisableAll);
					disableAllocated = Allocated(DisableAll, EnableAll);
					DisableAll();

					TestContext.WriteLine($"BENCH {count} lights {name}: enable all {Median(enable):F3} ms, disable all " +
					                      $"({(reverseDisable ? "last first" : "first first")}) {Median(disable):F3} ms, " +
					                      $"enable allocates {allocated / (double)count:F1} B managed per light, " +
					                      $"disable {disableAllocated / (double)count:F1} B");
				}

				Pass("no box", false, false);
				Pass("no box", false, true);
				Pass("one shared box", true, false);
				Pass("one shared box", true, true);

				// Box re-registration (mode switch: new handle) reaching every light using it.
				for (var i = 0; i < count; i++)
					lights[i].enabled = true;

				var toggles = new double[9];
				var toggleBytes = Allocated(() => box.SyncTransform = !box.SyncTransform);
				for (var round = 0; round < toggles.Length; round++)
				{
					var watch = Stopwatch.StartNew();
					box.SyncTransform = !box.SyncTransform;
					toggles[round] = Ms(watch.ElapsedTicks);
				}

				TestContext.WriteLine($"BENCH {count} lights on one box: box re-registration {Median(toggles):F3} ms, " +
				                      $"{toggleBytes} B managed");

				// Managed heap held by the subscriptions: lights enabled with the box vs without.
				for (var i = 0; i < count; i++)
					lights[i].enabled = false;

				for (var i = 0; i < count; i++)
					lights[i].ClipBoxes = ClipBoxSlots.None;

				var heapWithout = Heap();
				for (var i = 0; i < count; i++)
					lights[i].enabled = true;

				heapWithout = Heap() - heapWithout;
				for (var i = 0; i < count; i++)
					lights[i].enabled = false;

				var slotsWithBox = new ClipBoxSlots(new ClipBoxSlot(box, ClipBoxRole.Keep));
				for (var i = 0; i < count; i++)
					lights[i].ClipBoxes = slotsWithBox;

				var heapWith = Heap();
				for (var i = 0; i < count; i++)
					lights[i].enabled = true;

				heapWith = Heap() - heapWith;
				TestContext.WriteLine($"BENCH {count} lights: managed heap held once enabled: {heapWithout / (double)count:F1} B per " +
				                      $"light without a box, {heapWith / (double)count:F1} B with one shared box");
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

		[TestCase(1000)]
		[TestCase(4000)]
		public void Benchmark_LinkedLights(int count)
		{
			RequireBenchmark();
			var store = ScriptableObject.CreateInstance<LightStore>();
			var objects = new GameObject[count];
			var linked = new LinkedFakeLight[count];
			try
			{
				for (var i = 0; i < count; i++)
				{
					objects[i] = new GameObject($"Linked {i}") { hideFlags = HideFlags.HideAndDontSave };
					objects[i].SetActive(false);
					var light = objects[i].AddComponent<Light>();
					light.type = LightType.Spot;
					linked[i] = objects[i].AddComponent<LinkedFakeLight>();
					linked[i].OverrideStore = store;
					linked[i].enabled = false;
					objects[i].SetActive(true);
				}

				foreach (var reverse in new[] { false, true })
				{
					var enable = new double[5];
					var disable = new double[5];
					for (var round = 0; round < enable.Length; round++)
					{
						var watch = Stopwatch.StartNew();
						for (var i = 0; i < count; i++)
							linked[i].enabled = true;

						enable[round] = Ms(watch.ElapsedTicks);
						watch.Restart();
						for (var n = 0; n < count; n++)
							linked[reverse ? count - 1 - n : n].enabled = false;

						disable[round] = Ms(watch.ElapsedTicks);
					}

					TestContext.WriteLine($"BENCH {count} linked lights: enable all {Median(enable):F3} ms, disable all " +
					                      $"({(reverse ? "last first" : "first first")}) {Median(disable):F3} ms");
				}

				void EnableLinked()
				{
					for (var i = 0; i < count; i++)
						linked[i].enabled = true;
				}

				void DisableLinked()
				{
					for (var i = 0; i < count; i++)
						linked[i].enabled = false;
				}

				var linkedEnable = Allocated(EnableLinked, DisableLinked);
				var linkedDisable = Allocated(DisableLinked, EnableLinked);
				EnableLinked();
				TestContext.WriteLine($"BENCH {count} linked lights: enable allocates {linkedEnable / (double)count:F1} B managed per light, " +
				                      $"disable {linkedDisable / (double)count:F1} B");
				Report($"{count} linked lights PollAll (nothing changed)", Time(LinkedFakeLightSystem.PollAll, 20));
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
