using System;
using System.Diagnostics;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.Rendering.Capabilities;
using Unity.Collections;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Costs of the point light chord table: the CPU bake (job and upload apart), the GPU bakes (compute and full-screen
	/// triangle), settings changes on the pass and a whole render with and without the table. Runs only with
	/// <c>FULUMA_BENCHMARK</c> set; results in docs/dev/LookupTextures.md.
	/// </summary>
	public class PointLightChordTableBenchmarks
	{
		private static void RequireBenchmark()
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FULUMA_BENCHMARK")))
				Assert.Ignore("Set FULUMA_BENCHMARK=1 to run the benchmark.");
		}

		private static string Percentiles(double[] ms)
		{
			Array.Sort(ms);
			return $"min {ms[0]:F3}, median {ms[ms.Length / 2]:F3}, p90 {ms[(int)(0.9 * (ms.Length - 1))]:F3}, max {ms[^1]:F3} ms";
		}

		private static double[] Time(Action action, int runs, int warmUp = 3)
		{
			for (var i = 0; i < warmUp; i++)
				action();

			var samples = new double[runs];
			var watch = new Stopwatch();
			for (var i = 0; i < runs; i++)
			{
				watch.Restart();
				action();
				samples[i] = watch.Elapsed.TotalMilliseconds;
			}

			return samples;
		}

		/// <summary>
		/// One bake with its latency (recorded, submitted, finished: a 1-texel readback waits for the GPU), the CPU time to
		/// record and submit, and the GPU time per bake from 100 bakes in one command buffer.
		/// </summary>
		private static void MeasureGpuBake(string name, int rows, bool randomWrite, Action<CommandBuffer, RenderTexture, RenderTexture> record)
		{
			var target = PointLightChordTableGpuBaker.CreateTable(rows, 1, randomWrite);
			var segments = PointLightChordTableGpuBakeTests.CreateSegments(target);
			try
			{
				void Sync() => AsyncGPUReadback.Request(target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();

				using (var warm = new CommandBuffer())
				{
					record(warm, target, segments);
					Graphics.ExecuteCommandBuffer(warm);
					Sync();
				}

				var empty = Time(Sync, 20, warmUp: 0);

				var submit = new double[20];
				var latency = new double[20];
				var watch = new Stopwatch();
				for (var i = 0; i < latency.Length; i++)
				{
					using var commands = new CommandBuffer();
					watch.Restart();
					record(commands, target, segments);
					Graphics.ExecuteCommandBuffer(commands);
					submit[i] = watch.Elapsed.TotalMilliseconds;
					Sync();
					latency[i] = watch.Elapsed.TotalMilliseconds;
				}

				const int batch = 100;
				var emptyMin = empty.Min();
				var perBake = new double[5];
				for (var i = 0; i < perBake.Length; i++)
				{
					using var commands = new CommandBuffer();
					for (var b = 0; b < batch; b++)
						record(commands, target, segments);

					watch.Restart();
					Graphics.ExecuteCommandBuffer(commands);
					Sync();
					perBake[i] = (watch.Elapsed.TotalMilliseconds - emptyMin) / batch;
				}

				TestContext.WriteLine($"  {name} {rows} x {2 * rows}: GPU per bake (batch of {batch}) {Percentiles(perBake)}; "
				                      + $"CPU record + submit {Percentiles(submit)}; one bake incl. readback wait {Percentiles(latency)}; "
				                      + $"empty readback wait {Percentiles(empty)}");
			}
			finally
			{
				Object.DestroyImmediate(target);
				Object.DestroyImmediate(segments);
			}
		}

		[Test]
		public void Benchmark_Bake()
		{
			RequireBenchmark();

			var table = PointLightChordTable.Create(ChordTableReference.Model(0.6f));
			try
			{
				var workers = JobsUtility.JobWorkerCount;
				TestContext.WriteLine($"BENCHMARK chord table bake, {SystemInfo.processorType}, {workers} workers");

				foreach (var (name, unity, lamp, anisotropy) in new[]
				         {
					         ("isotropic", false, false, 0f), ("g 0.6", false, false, 0.6f), ("g 0.9", false, false, 0.9f),
					         ("g 0.6 Unity falloff", true, false, 0.6f), ("g 0.6 point lamp", false, true, 0.6f)
				         })
				{
					var samples = Time(() => PointLightChordTable.Bake(table, ChordTableReference.Model(anisotropy, unity, lamp)), 30);
					TestContext.WriteLine($"  bake + upload, {name}: {Percentiles(samples)}");
				}

				// The jobs alone (shared nodes, then the rows), parallel and on one thread (jobs run inline without workers), and
				// the upload alone.
				var data = new NativeArray<half2>(PointLightChordTable.Rows * PointLightChordTable.Columns, Allocator.Persistent);
				try
				{
					var model = ChordTableReference.Model(0.6f);
					JobHandle Schedule() => PointLightChordTable.ScheduleBake(PointLightChordTable.Rows, PointLightChordTable.Columns, model, data);

					TestContext.WriteLine($"  job only, {workers} workers: {Percentiles(Time(() => Schedule().Complete(), 50))}");

					// Each column layout's job (g 0.6), parallel.
					foreach (PointLightLookupAccuracy layout in System.Enum.GetValues(typeof(PointLightLookupAccuracy)))
					{
						var layoutModel = ChordTableReference.Model(0.6f, columns: layout);
						var layoutSamples = Time(() => PointLightChordTable.ScheduleBake(PointLightChordTable.Rows, PointLightChordTable.Columns,
							layoutModel, data).Complete(), 50);
						TestContext.WriteLine($"  job only, {layout}, {workers} workers: {Percentiles(layoutSamples)}");
					}

					JobsUtility.JobWorkerCount = 0;
					try
					{
						TestContext.WriteLine($"  job only, one thread: {Percentiles(Time(() => Schedule().Complete(), 30))}");
						foreach (PointLightLookupAccuracy layout in System.Enum.GetValues(typeof(PointLightLookupAccuracy)))
						{
							var layoutModel = ChordTableReference.Model(0.6f, columns: layout);
							var layoutSamples = Time(() => PointLightChordTable.ScheduleBake(PointLightChordTable.Rows, PointLightChordTable.Columns,
								layoutModel, data).Complete(), 30);
							TestContext.WriteLine($"  job only, {layout}, one thread: {Percentiles(layoutSamples)}");
						}
					}
					finally
					{
						JobsUtility.JobWorkerCount = workers;
					}

					TestContext.WriteLine($"  upload only (SetPixelData + Apply): {Percentiles(Time(() => PointLightChordTable.Upload(table, data), 50))}");
				}
				finally
				{
					data.Dispose();
				}

				// Create (texture allocation + first bake) of a fresh table.
				var created = Time(() => Object.DestroyImmediate(PointLightChordTable.Create(ChordTableReference.Model(0.5f))), 20);
				TestContext.WriteLine($"  Create (allocate + bake + upload + destroy): {Percentiles(created)}");
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}

		/// <summary>
		/// What changing settings costs the pass (keyword + texture on the two holders, rebake when the model changed), and
		/// a whole render with and without the table.
		/// </summary>
		[Test]
		public void Benchmark_PassSettingsAndRender()
		{
			RequireBenchmark();
			GpuRequirement.IgnoreUnlessFakeLightsDraw();

			using var scene = new RenderScene(1, 32);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.6f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.AddPointLight(new Vector3(0f, 0f, 7f), RenderScene.DefaultTestPointLight());
			scene.RenderLightContribution();

			var feature = scene.Feature;
			TestContext.WriteLine($"BENCHMARK point pass CPU, {SystemInfo.processorType}");

			// Settings (the feature setters re-apply the scattering: the pass's SetLookupTable + SetScattering, which only
			// describe the table). CPU bake: the next camera schedules a changed slice's jobs, completes and uploads them
			// (Benchmark_GpuBake has the GPU bakes). Through the scene, so the asset's settings come back afterwards.
			scene.UsePointLightLookupTable(PointLightChordTable.Rows, LookupTableBaking.Cpu);
			scene.RenderLightContribution();

			var toggle = false;
			TestContext.WriteLine("  ScatteringAnisotropy changed (describes the table only): "
			                      + Percentiles(Time(() => { toggle = !toggle; feature.ScatteringAnisotropy = toggle ? 0.6f : 0.7f; }, 50)));
			scene.RenderLightContribution();

			TestContext.WriteLine("  ScatteringAnisotropy changed, then a render (bakes and uploads the slice): "
			                      + Percentiles(Time(() => { toggle = !toggle; feature.ScatteringAnisotropy = toggle ? 0.6f : 0.7f; scene.RenderLightContribution(); }, 50)));

			feature.ScatteringAnisotropy = 0.6f;
			TestContext.WriteLine("  ScatteringAnisotropy same value: "
			                      + Percentiles(Time(() => feature.ScatteringAnisotropy = 0.6f, 200)));

			// Per camera: the table is a texture on the holder materials, synced to the copies only when a holder changes.
			// Whole-render wall time (readback included; profiler recorders don't update within one frame, which a test never
			// leaves).
			scene.RenderLightContribution();
			var samples = Time(() => scene.RenderLightContribution(), 100, warmUp: 5);
			TestContext.WriteLine($"  whole render (1 camera, 1 light, readback): {Percentiles(samples)}");
		}

		[Test]
		public void Benchmark_GpuBake()
		{
			RequireBenchmark();
			GpuRequirement.IgnoreWithoutGraphicsDevice();

			var (compute, material) = PointLightChordTableGpuBakeTests.LoadBakeShaders();
			var curves = PointLightChordTableGpuBakeTests.CreateCurves(1);
			var properties = new MaterialPropertyBlock();
			try
			{
				TestContext.WriteLine($"BENCHMARK chord table GPU bake, {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType})");

				foreach (var rows in new[] { 64, 128, 256, 512 })
				{
					if (GpuCapabilities.Current.SupportsComputeShaders && PointLightChordTableGpuBaker.KernelSupported(compute))
					{
						MeasureGpuBake("compute", rows, true,
							(commands, target, segments) => PointLightChordTableGpuBaker.BakeCompute(commands, compute, target, 0, ChordTableReference.Model(0.8f), curves, false));
					}

					MeasureGpuBake("triangle", rows, false,
						(commands, target, segments) => PointLightChordTableGpuBaker.BakeTriangle(commands, material, properties, segments, target, 0, ChordTableReference.Model(0.8f), curves, false));

					// The CPU job at the same size, for comparison.
					var texture = PointLightChordTable.Create(ChordTableReference.Model(0.8f), rows);
					var cpu = Time(() => PointLightChordTable.Bake(texture, ChordTableReference.Model(0.8f)), 20, warmUp: 1);
					Object.DestroyImmediate(texture);
					TestContext.WriteLine($"  CPU job + upload {rows} x {2 * rows}: {Percentiles(cpu)}");
				}
			}
			finally
			{
				Object.DestroyImmediate(material);
				Object.DestroyImmediate(curves);
			}
		}

		/// <summary>
		/// What the chord table holds per baking type, size and slice count: the table and the curve texture as Unity counts
		/// them (Profiler.GetRuntimeMemorySizeLong; a readable texture counts its CPU copy too), and the transient memory of
		/// a bake, from the formats.
		/// </summary>
		[Test]
		public void Benchmark_Memory()
		{
			RequireBenchmark();

			var (compute, material) = PointLightChordTableGpuBakeTests.LoadBakeShaders();
			try
			{
				TestContext.WriteLine($"BENCHMARK chord table memory ({SystemInfo.graphicsDeviceType})");
				foreach (var baking in new[] { LookupTableBaking.Cpu, LookupTableBaking.GpuRaster, LookupTableBaking.PreferGpuCompute })
				foreach (var rows in new[] { 64, PointLightChordTable.Rows, PointLightChordTable.MaxRows })
				foreach (var sliceCount in new[] { 1, 5 })
				{
					var slices = new PointLightChordSlice[sliceCount];
					for (var i = 0; i < sliceCount; i++)
						slices[i] = new PointLightChordSlice(ChordTableReference.Model(0.1f * i), null);

					using var holder = new PointLightChordTableHolder(compute, material.shader);
					holder.Update(rows, slices, baking);
					holder.BeforeCamera();

					var table = holder.Table;
					var readable = table is Texture2DArray array && array.isReadable;
					var columns = PointLightChordTable.ColumnsFor(rows);
					var perSlice = (long)rows * columns * 4;
					TestContext.WriteLine($"  {holder.Baking}, {rows} x {columns}, {sliceCount} slices: table {table.GetType().Name} "
					                      + $"{table.graphicsFormat}{(readable ? " readable" : "")} {Kb(UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(table))} "
					                      + $"(format: {Kb(perSlice * sliceCount)}), curves {Kb(UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(holder.Curves))} "
					                      + $"(format: {Kb((long)LightProfile.CurveSamples * sliceCount * 4)}); per slice bake, transient: "
					                      + BakeTransient(holder.Baking, rows, columns));
				}
			}
			finally
			{
				Object.DestroyImmediate(material);
			}

			static string Kb(long bytes) => $"{bytes / 1024.0:0.#} KB";

			// CPU: the values (half2) and the shared nodes (tangents + weights, double4); per worker one row of doubles.
			// Raster: the R32F segments target. Compute: 256 floats of group shared memory.
			static string BakeTransient(LookupTableBaking baking, int rows, int columns) => baking switch
			{
				LookupTableBaking.Cpu => $"values {Kb((long)rows * columns * 4)} + {Kb(columns * 8L)} per worker",
				LookupTableBaking.GpuRaster => $"segments {Kb((long)rows * columns * 4)} (GPU)",
				_ => "1 KB group shared memory (GPU)"
			};
		}
	}
}
