using System;
using System.Diagnostics;
using System.Reflection;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.MeshGeneration;
using Saesentsessis.MeshGeneration.Shapes;
using Saesentsessis.Rendering.Capabilities;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Where a pass rebuild (<see cref="FulumaRenderFeature.Create"/>) spends its time: the whole call, then each step it
	/// takes, timed alone (median of <see cref="Runs"/> runs after warm-up). Runs only with <c>FULUMA_BENCHMARK</c> set.
	/// The test assembly traces every GPU mirror holder with its creation stack (<see cref="MirrorHolderTracing"/>), which
	/// a rebuild outside the tests never pays: the breakdown runs without it, and one row shows the whole call with it.
	/// </summary>
	public class RebuildCostBenchmarks
	{
		private const int Runs = 21;
		private const int WarmUp = 3;

		private static void RequireBenchmark()
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FULUMA_BENCHMARK")))
				Assert.Ignore("Set FULUMA_BENCHMARK=1 to run the benchmark.");
		}

		private static double Median(double[] values)
		{
			var sorted = (double[])values.Clone();
			Array.Sort(sorted);
			return sorted[sorted.Length / 2];
		}

		/// <summary>
		/// Times <paramref name="step"/> (microseconds) and runs <paramref name="cleanUp"/> untimed after each run.
		/// </summary>
		private static void Measure(string name, Action step, Action cleanUp = null)
		{
			var times = new double[Runs];
			for (var run = -WarmUp; run < Runs; run++)
			{
				var start = Stopwatch.GetTimestamp();
				step();
				var end = Stopwatch.GetTimestamp();
				cleanUp?.Invoke();
				if (run >= 0)
					times[run] = (end - start) * 1e6 / Stopwatch.Frequency;
			}

			Array.Sort(times);
			TestContext.WriteLine($"{name,-64} {Median(times),9:F1} {times[Runs / 10],9:F1} {times[Runs - 1 - Runs / 10],9:F1}");
		}

		/// <summary>
		/// Where <see cref="SpotLightProxyMeshBuilder.CreateLods"/> spends its time for the built-in LODs: MeshGen's cone and
		/// cap generation, <see cref="SpotLightProxyLodJob"/> (proxy space + the shape fit: 181 probed outer angles, every cap
		/// vertex mapped and every cap face tested per probe, in double), and the Mesh object (writable mesh data, apply).
		/// </summary>
		[Test]
		public void Benchmark_SpotProxyMeshBreakdown()
		{
			RequireBenchmark();
			var data = SpotLightProxyArrayData.CreateDefault(Allocator.Persistent);
			var count = data.Length;
			var vertices = new NativeArray<float3>[count];
			var generated = new NativeArray<float3>[count];
			var indices = new NativeArray<ushort>[count];
			var cones = new HollowConeMeshDescriptor[count];
			var caps = new HollowHalfSphereMeshDescriptor[count];
			var shape = new NativeReference<SpotLightProxyShape>(Allocator.Persistent);
			int totalVertices = 0, totalIndices = 0, faces = 0;
			Mesh mesh = null;

			try
			{
				for (var lod = 0; lod < count; lod++)
				{
					var bands = data.GetBandResolutions(lod);
					caps[lod] = MeshGenerator.CreateHollowHalfSphereMeshDescriptor(bands);
					cones[lod] = MeshGenerator.CreateHollowConeMeshDescriptor(bands[0], math.PIHALF);
					vertices[lod] = new NativeArray<float3>(1 + caps[lod].VertexCount, Allocator.Persistent);
					generated[lod] = new NativeArray<float3>(1 + caps[lod].VertexCount, Allocator.Persistent);
					indices[lod] = new NativeArray<ushort>(cones[lod].IndexCount + caps[lod].IndexCount, Allocator.Persistent);
					totalVertices += vertices[lod].Length;
					totalIndices += indices[lod].Length;
					faces += caps[lod].IndexCount / 3;
				}

				void Generate()
				{
					for (var lod = 0; lod < count; lod++)
					{
						MeshGenerator.GenerateHollowConeMeshData(in cones[lod], vertices[lod].Slice(0, cones[lod].VertexCount),
							indices[lod].Slice(0, cones[lod].IndexCount));
						MeshGenerator.GenerateHollowHalfSphereMeshData(in caps[lod], vertices[lod].Slice(1),
							indices[lod].Slice(cones[lod].IndexCount), baseVertexIndex: 1);
					}
				}

				Generate();
				for (var lod = 0; lod < count; lod++)
					generated[lod].CopyFrom(vertices[lod]);

				TestContext.WriteLine($"BENCHMARK spot proxy mesh, {SystemInfo.processorType}: built-in LODs {count}, " +
				                      $"{totalVertices} vertices, {totalIndices / 3} triangles ({faces} cap faces)");
				TestContext.WriteLine($"{"Step",-64} {"median us",9} {"p10",9} {"p90",9}");
				Measure("SpotLightProxyMeshBuilder.CreateLods, cold (cache released)",
					() => mesh = SpotLightProxyMeshBuilder.CreateLods(data, SpotLightProxyArrayDescriptor.MaxLodCount).Mesh,
					() =>
					{
						Object.DestroyImmediate(mesh);
						SpotLightProxyLodCache.ReleaseAll();
					});
				Measure("SpotLightProxyMeshBuilder.CreateLods, cached (SpotLightProxyLodCache)",
					() => mesh = SpotLightProxyMeshBuilder.CreateLods(data, SpotLightProxyArrayDescriptor.MaxLodCount).Mesh,
					() => Object.DestroyImmediate(mesh));
				Measure("  MeshGen cone + cap generation, every LOD", Generate);
				Measure("  SpotLightProxyLodJob.Run (proxy space + fit), every LOD", () =>
				{
					for (var lod = 0; lod < count; lod++)
					{
						new SpotLightProxyLodJob
						{
							Vertices = vertices[lod],
							Bands = data.GetBandResolutions(lod),
							Indices = indices[lod],
							CapIndexStart = cones[lod].IndexCount,
							Shape = shape
						}.Run();
					}
				}, () =>
				{
					for (var lod = 0; lod < count; lod++)
						vertices[lod].CopyFrom(generated[lod]);
				});
				Measure("  Mesh: writable data, params, submeshes, apply, new Mesh", () =>
				{
					var meshes = Mesh.AllocateWritableMeshData(1);
					var meshData = meshes[0];
					meshData.SetVertexBufferParams(totalVertices, new VertexAttributeDescriptor(VertexAttribute.Position));
					meshData.SetIndexBufferParams(totalIndices, IndexFormat.UInt16);
					meshData.subMeshCount = count;
					int vertexOffset = 0, indexOffset = 0;
					for (var lod = 0; lod < count; lod++)
					{
						meshData.SetSubMesh(lod, new SubMeshDescriptor(indexOffset, indices[lod].Length)
						{
							baseVertex = vertexOffset,
							vertexCount = vertices[lod].Length,
							bounds = new Bounds(Vector3.zero, Vector3.one * 2f)
						}, MeshUpdateFlags.DontRecalculateBounds);
						vertexOffset += vertices[lod].Length;
						indexOffset += indices[lod].Length;
					}

					mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
					Mesh.ApplyAndDisposeWritableMeshData(meshes, mesh, MeshUpdateFlags.DontRecalculateBounds);
				}, () => Object.DestroyImmediate(mesh));
			}
			finally
			{
				for (var lod = 0; lod < count; lod++)
				{
					if (vertices[lod].IsCreated)
						vertices[lod].Dispose();
					if (generated[lod].IsCreated)
						generated[lod].Dispose();
					if (indices[lod].IsCreated)
						indices[lod].Dispose();
				}

				shape.Dispose();
				data.Dispose();
			}
		}

		[Test]
		public void Benchmark_RebuildBreakdown([Values(1f, 0.5f)] float lightBufferScale)
		{
			RequireBenchmark();
			var tracing = LightGpuMirror.TraceHoldersForTests;
			try
			{
				LightGpuMirror.TraceHoldersForTests = false;
				MeasureRebuild(lightBufferScale);
			}
			finally
			{
				LightGpuMirror.TraceHoldersForTests = tracing;
			}
		}

		private static void MeasureRebuild(float lightBufferScale)
		{
			using var scene = new RenderScene(size: 256);
			var feature = scene.Feature;
			scene.UseLightBufferScale(lightBufferScale);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddPointLight(new Vector3(1.5f, 1f, 5f));
			for (var i = 0; i < 3; i++)
				scene.RenderFrameAndWait();

			TestContext.WriteLine($"BENCHMARK rebuild, {SystemInfo.processorType}, {SystemInfo.graphicsDeviceName} " +
			                      $"({SystemInfo.graphicsDeviceType}), light buffer scale {lightBufferScale}, spot LODs " +
			                      $"{feature.UseSpotLightLods}, point LODs {feature.UsePointLightLods}");
			TestContext.WriteLine($"{"Step",-64} {"median us",9} {"p10",9} {"p90",9}");

			Measure("FulumaRenderFeature.Create (whole call)", feature.Create);
			LightGpuMirror.TraceHoldersForTests = true;
			Measure("FulumaRenderFeature.Create with mirror holder tracing (tests)", feature.Create);
			LightGpuMirror.TraceHoldersForTests = false;
			Measure("  new StackTrace(2, false).ToString() (holder tracing, per pass)", () => _ = new StackTrace(2, false).ToString());
			Measure("FulumaRenderFeature.Create + next frame", () =>
			{
				feature.Create();
				scene.RenderFrameAndWait();
			});
			Measure("Next frame without a rebuild", scene.RenderFrameAndWait);

			var flags = BindingFlags.Instance | BindingFlags.NonPublic;
			var assignDefaultShaders = typeof(FulumaRenderFeature).GetMethod("AssignDefaultShaders", flags);
			var findRendererData = typeof(FulumaRenderFeature).GetMethod("FindRendererData", flags);
			var applyScattering = typeof(FulumaRenderFeature).GetMethod("ApplyScattering", flags);
			Measure("  AssignDefaultShaders (reflection call)", () => assignDefaultShaders.Invoke(feature, null));
			Measure("  FindRendererData (reflection call)", () => findRendererData.Invoke(feature, null));
			Measure("  ApplyScattering (reflection call)", () => applyScattering.Invoke(feature, null));

			var spotLods = feature.UseSpotLightLods ? SpotLightProxyArrayDescriptor.MaxLodCount : 1;
			var pointLods = feature.UsePointLightLods ? PointLightProxyArrayDescriptor.MaxLodCount : 1;
			Mesh mesh = null;
			Measure("  SpotLightProxyMeshBuilder.CreateLods", () => mesh = SpotLightProxyMeshBuilder.CreateLods(feature.SpotLightDescriptor, spotLods).Mesh,
				() => Object.DestroyImmediate(mesh));
			Measure("  PointLightProxyMeshBuilder.CreateLods", () => mesh = PointLightProxyMeshBuilder.CreateLods(feature.PointLightDescriptor, pointLods).Mesh,
				() => Object.DestroyImmediate(mesh));
			Measure("  Mesh destroy (spot LODs)", () => Object.DestroyImmediate(mesh),
				() => mesh = SpotLightProxyMeshBuilder.CreateLods(feature.SpotLightDescriptor, spotLods).Mesh);
			Object.DestroyImmediate(mesh);

			var spotShader = feature.SpotLightShader;
			var pointShader = feature.PointLightShader;
			Measure("  GpuCapabilities.Current", () => _ = GpuCapabilities.Current);
			Measure("  new LocalKeyword (one, spot shader)", () => _ = new LocalKeyword(spotShader, "_FULUMA_WIDE_CONES"));
			SpotLightCuller spotCuller = null;
			Measure("  new SpotLightCuller", () => spotCuller = new SpotLightCuller(), () => spotCuller.Dispose());
			PointLightCuller pointCuller = null;
			Measure("  new PointLightCuller", () => pointCuller = new PointLightCuller(), () => pointCuller.Dispose());
			Material material = null;
			Measure("  new Material(spot shader)", () => material = new Material(spotShader) { hideFlags = HideFlags.HideAndDontSave },
				() => Object.DestroyImmediate(material));
			Measure("  new Material(point shader)", () => material = new Material(pointShader) { hideFlags = HideFlags.HideAndDontSave },
				() => Object.DestroyImmediate(material));

			FulumaLightBufferPass lightBuffer = null;
			if (lightBufferScale < 1f)
			{
				Measure("  FulumaLightBufferPass.TryCreate", () => lightBuffer = FulumaLightBufferPass.TryCreate(feature.LightBufferShader,
					lightBufferScale, feature.LightBufferUpsample, feature.LightBufferLights, feature.LargeLightScreenSize, feature.UseSceneDepth),
					() => lightBuffer.Dispose());
			}

			FulumaSpotLightRenderPass spot = null;
			FulumaSpotLightRenderPass CreateSpot() => new(feature.Store, spotShader, feature.SpotLightBufferSize, feature.SpotLightDescriptor,
				feature.UseSpotLightLods, lightBuffer, feature.UseSceneDepth, feature.ClipBoxBufferSize, feature.DynamicBufferCount,
				feature.GpuBufferType, feature.PointLightBufferSize);
			FulumaPointLightRenderPass point = null;
			FulumaPointLightRenderPass CreatePoint() => new(feature.Store, pointShader, feature.PointLightBufferSize, feature.PointLightDescriptor,
				feature.UsePointLightLods, lightBuffer, feature.UseSceneDepth, feature.SpotLightBufferSize, feature.ClipBoxBufferSize,
				feature.DynamicBufferCount, feature.GpuBufferType, feature.LookupTableComputeShader, feature.LookupTableRasterShader);

			if (lightBufferScale < 1f)
				lightBuffer = FulumaLightBufferPass.TryCreate(feature.LightBufferShader, lightBufferScale, feature.LightBufferUpsample,
					feature.LightBufferLights, feature.LargeLightScreenSize, feature.UseSceneDepth);

			try
			{
				Measure("  new FulumaSpotLightRenderPass", () => spot = CreateSpot(), () => spot.Dispose());
				Measure("  FulumaSpotLightRenderPass.Dispose", () => spot.Dispose(), () => spot = CreateSpot());
				spot.Dispose();
				Measure("  new FulumaPointLightRenderPass", () => point = CreatePoint(), () => point.Dispose());
				Measure("  FulumaPointLightRenderPass.Dispose", () => point.Dispose(), () => point = CreatePoint());
				point.Dispose();
			}
			finally
			{
				lightBuffer?.Dispose();
			}
		}
	}
}
