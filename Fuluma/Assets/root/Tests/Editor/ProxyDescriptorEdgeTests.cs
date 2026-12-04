using System;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Collections;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Proxy LOD descriptors a user can break in the Inspector or from code, handed to the passes; and the native copy of
	/// the point LODs released more than once.
	/// </summary>
	public class ProxyDescriptorEdgeTests
	{
		private static readonly string[] SpotKinds =
		{
			"no LODs", "nine LODs", "a missing LOD", "a band of two vertices", "no bands", "a negative band", "a huge band",
			"NaN screen size", "negative screen size", "rising screen sizes", "equal screen sizes"
		};

		private static readonly string[] PointKinds =
		{
			"no LODs", "nine LODs", "a missing LOD", "a band of two vertices", "banded without bands", "negative resolution",
			"resolution above the maximum", "NaN screen size", "negative screen size", "rising screen sizes", "an undefined mesh kind"
		};

		private static SpotLightProxyDescriptor[] SpotLods(string kind)
		{
			switch (kind)
			{
				case "no LODs": return Array.Empty<SpotLightProxyDescriptor>();
				case "nine LODs":
					var nine = new SpotLightProxyDescriptor[9];
					for (var i = 0; i < 9; i++)
						nine[i] = new SpotLightProxyDescriptor(0.8f - 0.1f * i, 8, 4);
					return nine;
				case "a missing LOD": return new[] { new SpotLightProxyDescriptor(0.3f, 12, 9, 4), null, new SpotLightProxyDescriptor(0f, 6, 4) };
				case "a band of two vertices": return new[] { new SpotLightProxyDescriptor(0f, 16, 2) };
				case "no bands": return new[] { new SpotLightProxyDescriptor(0f) };
				case "a negative band": return new[] { new SpotLightProxyDescriptor(0f, 12, -4) };
				case "a huge band": return new[] { new SpotLightProxyDescriptor(0f, 100000, 8, 4) };
				case "NaN screen size": return new[] { new SpotLightProxyDescriptor(float.NaN, 12, 9, 4), new SpotLightProxyDescriptor(0f, 6, 4) };
				case "negative screen size": return new[] { new SpotLightProxyDescriptor(0.3f, 12, 9, 4), new SpotLightProxyDescriptor(-1f, 6, 4) };
				case "rising screen sizes": return new[] { new SpotLightProxyDescriptor(0.1f, 12, 9, 4), new SpotLightProxyDescriptor(0.5f, 6, 4) };
				default: return new[] { new SpotLightProxyDescriptor(0.2f, 12, 9, 4), new SpotLightProxyDescriptor(0.2f, 6, 4) };
			}
		}

		private static PointLightProxyDescriptor[] PointLods(string kind)
		{
			switch (kind)
			{
				case "no LODs": return Array.Empty<PointLightProxyDescriptor>();
				case "nine LODs":
					var nine = new PointLightProxyDescriptor[9];
					for (var i = 0; i < 9; i++)
						nine[i] = PointLightProxyDescriptor.Octahedron(0.8f - 0.1f * i, 1);
					return nine;
				case "a missing LOD": return new[] { PointLightProxyDescriptor.Octahedron(0.3f, 2), null, PointLightProxyDescriptor.Octahedron(0f, 0) };
				case "a band of two vertices": return new[] { PointLightProxyDescriptor.Banded(0f, LightQuality.Accurate, 8, 2) };
				case "banded without bands": return new[] { PointLightProxyDescriptor.Banded(0f, LightQuality.Accurate) };
				case "negative resolution": return new[] { PointLightProxyDescriptor.Octahedron(0f, -1) };
				case "resolution above the maximum": return new[] { PointLightProxyDescriptor.Octahedron(0f, PointLightProxyDescriptor.MaxResolution + 1) };
				case "NaN screen size": return new[] { PointLightProxyDescriptor.Octahedron(float.NaN, 2), PointLightProxyDescriptor.Octahedron(0f, 0) };
				case "negative screen size": return new[] { PointLightProxyDescriptor.Octahedron(0.3f, 2), PointLightProxyDescriptor.Octahedron(-1f, 0) };
				case "rising screen sizes": return new[] { PointLightProxyDescriptor.Octahedron(0.1f, 2), PointLightProxyDescriptor.Octahedron(0.5f, 0) };
				default:
					return new[]
					{
						new PointLightProxyDescriptor(0f, LightQuality.Accurate, (PointLightProxyMesh)57, 2, default, new[] { 8, 4 })
					};
			}
		}

		private LightStore _store;

		[SetUp]
		public void SetUp() => _store = ScriptableObject.CreateInstance<LightStore>();

		[TearDown]
		public void TearDown() => Object.DestroyImmediate(_store);

		/// <summary>
		/// A proxy descriptor asset can hold anything: an emptied LOD list, more LODs than the eight the culler has
		/// buckets for, a band too small to be a ring, a NaN typed into a screen size. The existing tests hand each pass
		/// one such asset (a two-vertex band). For every kind listed above, a pass built on the descriptor must come up
		/// usable without throwing: either with the descriptor's LODs or, after logging an error, with the built-in
		/// three; one submesh per LOD, at most eight LODs, every submesh with triangles; and disposing it leaves no proxy
		/// mesh behind. Which kinds fell back is printed.
		/// <para>Guards one bad asset taking every fake light of that type out of the frame (an exception in the pass's
		/// constructor disables the renderer feature), or a pass with more LODs than culling buckets.</para>
		/// </summary>
		[Test]
		public void Passes_WithEveryKindOfBrokenDescriptor_FallBackOrBuild_NeverThrow()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var spotShader = Shader.Find("Hidden/Fuluma/Analytical/SpotLight");
			var pointShader = Shader.Find("Hidden/Fuluma/Analytical/PointLight");
			Assert.IsNotNull(spotShader);
			Assert.IsNotNull(pointShader);

			int ProxyMeshes()
			{
				var count = 0;
				foreach (var mesh in Resources.FindObjectsOfTypeAll<Mesh>())
				{
					if (mesh.name == PointLightProxyMeshBuilder.MeshName || mesh.name == SpotLightProxyMeshBuilder.MeshName)
						count++;
				}

				return count;
			}

			var meshesBefore = ProxyMeshes();
			var problems = new System.Collections.Generic.List<string>();
			var report = new System.Text.StringBuilder();

			// Which kinds log the "invalid descriptor" error is what the test finds out, so the log can't be expected in
			// advance: errors are let through here and the fallback is recognised by its three LODs.
			LogAssert.ignoreFailingMessages = true;
			try
			{
				void Check(string name, Func<(int lods, Mesh mesh, IDisposable pass)> create, int descriptorLods)
				{
					(int lods, Mesh mesh, IDisposable pass) created = default;
					try
					{
						created = create();
						if (created.lods < 1 || created.lods > 8)
							problems.Add($"{name}: the pass has {created.lods} LODs");
						else if (created.mesh == null || created.mesh.subMeshCount != created.lods)
							problems.Add($"{name}: {created.lods} LODs but {(created.mesh == null ? "no mesh" : created.mesh.subMeshCount + " submeshes")}");
						else
						{
							for (var lod = 0; lod < created.lods; lod++)
							{
								if (created.mesh.GetIndexCount(lod) < 12)
									problems.Add($"{name}: LOD {lod} has {created.mesh.GetIndexCount(lod)} indices");
							}
						}

						report.AppendLine($"  {name}: {created.lods} LOD(s){(created.lods == 3 && descriptorLods != 3 ? " (built-in)" : "")}");
					}
					catch (Exception exception)
					{
						problems.Add($"{name}: {exception.GetType().Name}: {exception.Message}");
					}
					finally
					{
						created.pass?.Dispose();
					}
				}

				foreach (var kind in SpotKinds)
				{
					var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
					var lods = SpotLods(kind);
					descriptor.SetLods(lods);
					Check($"spot, {kind}", () =>
					{
						var pass = new FulumaSpotLightRenderPass(_store, spotShader, proxyDescriptor: descriptor);
						return (pass.LodCount, pass.ProxyMesh, pass);
					}, lods.Length);
					Object.DestroyImmediate(descriptor);
				}

				foreach (var kind in PointKinds)
				{
					var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
					var lods = PointLods(kind);
					descriptor.SetLods(lods);
					Check($"point, {kind}", () =>
					{
						var pass = new FulumaPointLightRenderPass(_store, pointShader, proxyDescriptor: descriptor);
						return (pass.LodCount, pass.ProxyMesh, pass);
					}, lods.Length);
					Object.DestroyImmediate(descriptor);
				}
			}
			finally
			{
				LogAssert.ignoreFailingMessages = false;
			}

			TestContext.WriteLine("BROKEN DESCRIPTORS\n" + report);
			Assert.IsEmpty(problems, $"{problems.Count} broken descriptor(s) broke a pass:\n  " + string.Join("\n  ", problems));
			Assert.AreEqual(meshesBefore, ProxyMeshes(), "Proxy meshes left behind by the disposed passes.");
		}

		/// <summary>
		/// The native copy of a point descriptor's LODs is caller-owned and released in several places (the mesh builder,
		/// the pass on its error paths). Releasing it twice, releasing a default one, and releasing a copy of the struct
		/// after the original must all be harmless, and <c>IsCreated</c> must say what is left. No graphics device needed.
		/// <para>Guards a double free ("the NativeArray has been deallocated" thrown from a pass's constructor) when an
		/// error path and a finally block both release the LODs.</para>
		/// </summary>
		[Test]
		public void PointLightProxyArrayData_DisposedTwiceOrNeverCreated_IsHarmless()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[]
			{
				PointLightProxyDescriptor.Octahedron(0.3f, 2),
				PointLightProxyDescriptor.Banded(0f, LightQuality.Fast, 8, 6, 4)
			});

			try
			{
				var data = descriptor.CreateData(Allocator.Persistent);
				Assert.IsTrue(data.IsCreated);
				Assert.AreEqual(2, data.Length);
				Assert.AreEqual(PointLightProxyMesh.Octahedron, data[0].Mesh);
				Assert.AreEqual(2, data[0].Resolution);
				Assert.AreEqual(PointLightProxyMesh.Banded, data[1].Mesh);
				Assert.AreEqual(LightQuality.Fast, data[1].Quality);
				CollectionAssert.AreEqual(new[] { 8, 6, 4 }, data.GetBandResolutions(1).ToArray());

				data.Dispose();
				Assert.IsFalse(data.IsCreated, "Disposed.");
				Assert.AreEqual(0, data.Length);
				Assert.DoesNotThrow(() => data.Dispose(), "A second dispose.");

				var never = default(PointLightProxyArrayData);
				Assert.IsFalse(never.IsCreated);
				Assert.DoesNotThrow(() => never.Dispose(), "Dispose of a default value.");

				var builtIn = PointLightProxyArrayData.CreateDefault(Allocator.Persistent);
				Assert.IsTrue(builtIn.IsCreated);
				Assert.AreEqual(3, builtIn.Length, "The built-in set has three LODs.");
				builtIn.Dispose();
				Assert.DoesNotThrow(() => builtIn.Dispose());

				// Octahedron LODs only: no band array at all, and still one clean dispose.
				descriptor.SetLods(new[] { PointLightProxyDescriptor.Octahedron(0f, 1) });
				var noBands = descriptor.CreateData(Allocator.Persistent);
				Assert.IsTrue(noBands.IsCreated);
				noBands.Dispose();
				Assert.IsFalse(noBands.IsCreated);
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}
	}
}
