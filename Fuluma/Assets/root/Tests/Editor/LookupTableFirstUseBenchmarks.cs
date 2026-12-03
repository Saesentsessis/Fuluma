using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.Fuluma.Utils;
using UnityEngine;
using UnityEngine.Rendering;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// What creating a lookup table's texture on its first use (instead of at the settle) would cost: a cold table's
	/// settle (texture creation, CPU bake jobs scheduled or GPU bakes marked) and, right after it, the wait a camera would
	/// have before drawing (the CPU bake finished and uploaded, or the GPU bakes recorded), per baking type, rows and slice
	/// count; and the time a real frame leaves between the settle and its first camera, which today hides part of a CPU
	/// bake. Runs only with <c>FULUMA_BENCHMARK</c> set; results in docs/dev/LookupTextures.md.
	/// </summary>
	public class LookupTableFirstUseBenchmarks
	{
		private const int Runs = 8;

		private static void RequireBenchmark()
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FULUMA_BENCHMARK")))
				Assert.Ignore("Set FULUMA_BENCHMARK=1 to run the benchmark.");
		}

		private static double Median(List<double> ms)
		{
			ms.Sort();
			return ms[ms.Count / 2];
		}

		private static double Max(List<double> ms) => ms[^1];

		[Test]
		public void Benchmark_ColdTable_SettleThenFirstCamera(
			[Values(LookupTableBaking.CPU, LookupTableBaking.GPURaster, LookupTableBaking.PreferGPUCompute)] LookupTableBaking baking)
		{
			RequireBenchmark();
			GpuRequirement.IgnoreUnlessFakeLightsDraw();

			var compute = Resources.FindObjectsOfTypeAll<ComputeShader>();
			ComputeShader bakeCompute = null;
			foreach (var shader in compute)
			{
				if (shader.name == PointLightChordTableGpuBaker.ComputeShaderName)
					bakeCompute = shader;
			}

			if (bakeCompute == null)
			{
				var guids = UnityEditor.AssetDatabase.FindAssets($"t:ComputeShader {PointLightChordTableGpuBaker.ComputeShaderName}");
				if (guids.Length > 0)
					bakeCompute = UnityEditor.AssetDatabase.LoadAssetAtPath<ComputeShader>(UnityEditor.AssetDatabase.GUIDToAssetPath(guids[0]));
			}

			var raster = Shader.Find(PointLightChordTableGpuBaker.ShaderName);
			TestContext.WriteLine($"baking {baking} (compute shader {(bakeCompute != null ? "found" : "missing")}, raster {(raster != null ? "found" : "missing")})");

			foreach (var rows in new[] { 64, 128, 256, 512 })
			{
				foreach (var slices in new[] { 1, 4, 16 })
				{
					var settle = new List<double>();
					var camera = new List<double>();
					var actual = LookupTableBaking.CPU;
					for (var run = 0; run < Runs + 1; run++)
					{
						// Accurate columns: never the table of the project's renderer feature (sqrt columns).
						var key = new LookupTableKey(LookupTableKind.PointChord, rows, PointLightLookupAccuracy.AccurateChordColumns);
						var table = LookupTableRegistry.Acquire(key);
						var consumer = new Consumer(table, baking, bakeCompute, raster, slices, run);
						LookupTableRegistry.Register(consumer);
						try
						{
							var watch = Stopwatch.StartNew();
							LookupTableRegistry.Settle();
							var settleMs = watch.Elapsed.TotalMilliseconds;

							watch.Restart();
							table.BeforeCamera();
							if (table.Baking != LookupTableBaking.CPU)
							{
								var cmd = new CommandBuffer { name = "Fuluma First Use Benchmark" };
								table.BakeOnGpu(cmd);
								Graphics.ExecuteCommandBuffer(cmd);
								cmd.Release();
							}

							var cameraMs = watch.Elapsed.TotalMilliseconds;
							actual = table.Baking;

							// The first run warms shaders and allocators up.
							if (run > 0)
							{
								settle.Add(settleMs);
								camera.Add(cameraMs);
							}
						}
						finally
						{
							LookupTableRegistry.Unregister(consumer);
							LookupTableRegistry.Release(table);
							LookupTableRegistry.ReleaseUnused();
							LookupTableRegistry.Settle();
						}
					}

					var settleMedian = Median(settle);
					var cameraMedian = Median(camera);
					TestContext.WriteLine(
						$"FIRSTUSE {actual} {rows}x{2 * rows} slices {slices}: settle {settleMedian:F3} ms (max {Max(settle):F3}), " +
						$"first camera {cameraMedian:F3} ms (max {Max(camera):F3}), both on first use {settleMedian + cameraMedian:F3} ms");
				}
			}
		}

		/// <summary>
		/// The time a real frame leaves between the lookup settle (at the context's start) and the first camera's start,
		/// which today overlaps a CPU bake scheduled at the settle; the camera's own culling and setup add to it before a
		/// light pass prepares.
		/// </summary>
		[Test]
		public void Benchmark_FrameGap_SettleToFirstCamera()
		{
			RequireBenchmark();

			using var scene = new RenderScene(1, 64);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f));

			var watch = new Stopwatch();
			var gaps = new List<double>();
			void OnContext(ScriptableRenderContext context, List<Camera> cameras) => watch.Restart();
			void OnCamera(ScriptableRenderContext context, Camera camera)
			{
				if (watch.IsRunning)
					gaps.Add(watch.Elapsed.TotalMilliseconds);

				watch.Reset();
			}

			// Subscribed after the mirrors, so the context hook times from the end of their upload and settle.
			RenderPipelineManager.beginContextRendering += OnContext;
			RenderPipelineManager.beginCameraRendering += OnCamera;
			try
			{
				for (var i = 0; i < 20; i++)
					scene.RenderLightContribution();
			}
			finally
			{
				RenderPipelineManager.beginContextRendering -= OnContext;
				RenderPipelineManager.beginCameraRendering -= OnCamera;
			}

			TestContext.WriteLine($"FRAMEGAP settle -> first camera: median {Median(gaps):F3} ms, max {Max(gaps):F3} ms ({gaps.Count} frames)");
		}

		/// <summary>
		/// Asks for <c>slices</c> keys never baked before (the run number in the anisotropy), so every settle is cold.
		/// </summary>
		private sealed class Consumer : ILookupTableConsumer
		{
			private readonly LookupTable _table;
			private readonly LookupTableBaking _baking;
			private readonly ComputeShader _compute;
			private readonly Shader _raster;
			private readonly int _slices;
			private readonly int _run;

			public Consumer(LookupTable table, LookupTableBaking baking, ComputeShader compute, Shader raster, int slices, int run)
			{
				_table = table;
				_baking = baking;
				_compute = compute;
				_raster = raster;
				_slices = slices;
				_run = run;
			}

			public void CollectLookupRequests(LookupRequestList requests)
			{
				requests.Configure(_table, _baking, _compute, _raster, LookupTableStrategy.LeastMemory);
				for (var i = 0; i < _slices; i++)
				{
					var anisotropy = 0.05f + 0.9f * (i + 1) / (_slices + 1) + 0.0001f * _run;
					requests.Add(_table, i, new LookupSliceKey(UnityObjectId.None, anisotropy, DistanceFalloff.RangeScaled,
						LampGlare.None), null, 0f);
				}
			}
		}
	}
}
