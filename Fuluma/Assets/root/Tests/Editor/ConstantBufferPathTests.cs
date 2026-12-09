using System;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.Rendering.Capabilities;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The constant-buffer path (<see cref="GpuBufferType.Constant"/>) against the structured one on a GPU that has both:
	/// the same picture with regions split into several windows (16 and 64 KB), clip classes and both pools; and the clip
	/// box table's limit. The whole render suite runs on it too with <c>FULUMA_GPU_BUFFER_TYPE=Constant</c> (or
	/// <c>ConstantSmall</c>).
	/// </summary>
	public class ConstantBufferPathTests
	{
		// ---------- Helpers ----------

		private static void RequireBothBufferTypes()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();
			var device = GpuCapabilities.Current;
			if (GpuBufferTypes.SupportsStructured(device) == false || GpuBufferTypes.SupportsConstant(device) == false)
				Assert.Ignore("Needs a GPU with both structured and constant buffers to compare them.");
		}

		/// <summary>
		/// Renders the scene <paramref name="build"/> makes through one GPU buffer type.
		/// </summary>
		/// <param name="afterLitRender">Runs right after the render with the lights (stats are that render's then).</param>
		private static LightContribution Render(GpuBufferType type, bool smallWindow, Action<RenderScene> build,
			Action<RenderScene> afterLitRender = null, int size = 64)
		{
			using var scene = new RenderScene(size: size);
			scene.UseGpuBufferType(type, smallWindow);
			build(scene);
			var glow = scene.RenderLightContribution(() => afterLitRender?.Invoke(scene));
			Assert.AreEqual(type == GpuBufferType.Constant ? GpuBufferStorage.Constant : GpuBufferStorage.Structured,
				scene.Feature.ActiveGpuBufferType);
			return glow;
		}

		private static void AssertSamePicture(LightContribution expected, LightContribution actual, string message)
		{
			Assert.Greater(expected.MaxLuminance, 0f, "The scene should glow.");
			var worst = 0f;
			for (var y = 0; y < expected.Size; y++)
			for (var x = 0; x < expected.Size; x++)
			{
				var a = expected.Pixel(x, y);
				var b = actual.Pixel(x, y);
				worst = Mathf.Max(worst, Mathf.Max(Mathf.Abs(a.r - b.r), Mathf.Max(Mathf.Abs(a.g - b.g), Mathf.Abs(a.b - b.b))));
			}

			// Half-float targets: splitting a region into several draws changes the order of the additive blends, which
			// rounds differently (a few 1e-4); a missing or misplaced light differs by far more.
			Assert.LessOrEqual(worst, 2e-3f, message);
		}

		/// <summary>
		/// <paramref name="columns"/> x <paramref name="rows"/> small lights facing the camera, all the same size on screen
		/// (one LOD, one region per pool).
		/// </summary>
		private static void AddLightGrid(RenderScene scene, int columns, int rows, bool dynamic = false)
		{
			scene.SetCamera(Vector3.zero, Vector3.forward, 60f);
			scene.UseDynamicLights(dynamic);
			var data = RenderScene.DefaultTestLight();
			data.Range = 0.6f;
			data.OuterAngleDegrees = 50f;
			data.InnerAngleDegrees = 20f;

			for (var row = 0; row < rows; row++)
			for (var column = 0; column < columns; column++)
			{
				var position = new Vector3((column + 0.5f) / columns * 10f - 5f, (row + 0.5f) / rows * 10f - 5f, 12f);
				scene.AddLight(position, Quaternion.LookRotation(Vector3.back), data);
			}
		}

		// ---------- Tests ----------

		/// <summary>
		/// One region far bigger than a window (2,600 lights: over 2,048 per 64 KB window and 512 per 16 KB window) draws in
		/// several windows, each starting at an aligned offset and its own first row, and looks like the structured path.
		/// </summary>
		[Test]
		public void Constant_DrawsLikeStructured_WithRegionsAcrossWindows([Values(false, true)] bool smallWindow,
			[Values(false, true)] bool dynamic)
		{
			RequireBothBufferTypes();

			void Build(RenderScene scene) => AddLightGrid(scene, 52, 50, dynamic);
			var structured = Render(GpuBufferType.PreferStructured, false, Build);
			var constant = Render(GpuBufferType.Constant, smallWindow, Build, scene =>
			{
				var pass = scene.Feature.SpotLightRenderPass;
				Assert.AreEqual(smallWindow ? GpuCapabilities.MinimumConstantWindowBytes : GpuCapabilities.LargeConstantWindowBytes,
					pass.ConstantWindowBytes);
				Assert.Greater(FulumaProfiling.LastVisibleSpotLights, pass.ConstantWindowBytes / 32, "One region should need several windows.");
			});

			AssertSamePicture(structured, constant, "Constant buffers should draw what structured buffers draw.");
		}

		/// <summary>
		/// Lights of every clip class (plain rows first in each region, clip rows after), with the box table's references
		/// rewritten, look like the structured path.
		/// </summary>
		[Test]
		public void Constant_DrawsClipClassesLikeStructured([Values(false, true)] bool smallWindow)
		{
			RequireBothBufferTypes();

			void Build(RenderScene scene)
			{
				scene.SetCamera(Vector3.zero, Vector3.forward, 70f);
				scene.UseClipBoxes(true, FulumaSpotLightRenderPass.MaxClipBoxPieces);

				var room = scene.AddClipBox(Matrix4x4.TRS(new Vector3(0f, -1f, 6f), Quaternion.Euler(0f, 20f, 10f), Vector3.one),
					new ClipBoxData { Size = new Vector3(6f, 3f, 6f) });
				var pillar = scene.AddClipBox(Matrix4x4.TRS(new Vector3(0.4f, 0f, 6f), Quaternion.Euler(0f, 35f, 0f), Vector3.one),
					new ClipBoxData { Size = new Vector3(0.6f, 6f, 0.6f) });
				var shelf = scene.AddClipBox(Matrix4x4.TRS(new Vector3(-0.5f, 0.8f, 6.5f), Quaternion.Euler(0f, 0f, 15f), Vector3.one),
					new ClipBoxData { Size = new Vector3(3f, 0.4f, 3f) });

				var data = RenderScene.DefaultTestLight();
				data.InnerAngleDegrees = 30f;
				data.OuterAngleDegrees = 60f;
				var up = Quaternion.LookRotation(Vector3.up);
				scene.AddLight(new Vector3(-2f, -2.5f, 7f), up, data);
				scene.AddLight(new Vector3(0f, -2.5f, 6f), up, data, ClipBoxReference.Keep(room));
				scene.AddLight(new Vector3(1.5f, -2.5f, 5f), up, data, ClipBoxReference.Subtract(pillar));
				scene.AddLight(new Vector3(-0.5f, -2.5f, 8f), up, data, ClipBoxReference.Keep(room), ClipBoxReference.Subtract(pillar));
				scene.AddLight(new Vector3(-1.2f, -2.5f, 5.5f), up, data, ClipBoxReference.Keep(room), ClipBoxReference.Keep(pillar));
				scene.AddLight(new Vector3(1.0f, -2.5f, 8.5f), up, data, ClipBoxReference.Subtract(pillar), ClipBoxReference.Subtract(shelf));
				scene.AddLight(new Vector3(0.3f, -2.5f, 9f), up, data, ClipBoxReference.Keep(room), ClipBoxReference.Subtract(pillar),
					ClipBoxReference.Subtract(shelf));
				scene.AddLight(new Vector3(2.2f, -2.5f, 6.5f), up, data);
			}

			var structured = Render(GpuBufferType.PreferStructured, false, Build, size: 48);
			var constant = Render(GpuBufferType.Constant, smallWindow, Build, size: 48);
			AssertSamePicture(structured, constant, "Clip classes through constant buffers should draw what structured buffers draw.");
		}

		/// <summary>
		/// More distinct clip boxes than one table holds (340 with 16 KB windows, the empty box aside): the lights whose boxes don't fit are
		/// skipped and counted, with one warning; the rest draw.
		/// </summary>
		[Test]
		public void Constant_SkipsLightsPastTheClipBoxTable()
		{
			RequireBothBufferTypes();

			const int lights = 400;
			var capacity = SpotLightRecords.ClipBoxLimit(GpuCapabilities.MinimumConstantWindowBytes / SpotLightRecords.RowBytes);

			LogAssert.Expect(LogType.Warning, new Regex($"{lights - capacity} fake spot lights were not drawn.*{capacity} distinct clip boxes"));
			var glow = Render(GpuBufferType.Constant, true, scene =>
			{
				scene.SetCamera(Vector3.zero, Vector3.forward, 60f);
				scene.UseClipBoxes(true);
				var data = RenderScene.DefaultTestLight();
				data.Range = 0.6f;

				// Every light keeps its own box, big enough not to clip it.
				for (var i = 0; i < lights; i++)
				{
					var position = new Vector3((i % 20 + 0.5f) / 20f * 10f - 5f, (i / 20 + 0.5f) / 20f * 10f - 5f, 12f);
					var box = scene.AddClipBox(Matrix4x4.Translate(position), new ClipBoxData { Size = Vector3.one * 2f });
					scene.AddLight(position, Quaternion.LookRotation(Vector3.back), data, ClipBoxReference.Keep(box));
				}
			}, scene =>
			{
				Assert.AreEqual(lights, FulumaProfiling.LastVisibleSpotLights, "Every light should be visible.");
				Assert.AreEqual(lights - capacity, FulumaProfiling.LastSkippedClipBoxSpotLights);
			});

			Assert.Greater(glow.MaxLuminance, 0f, "The lights that fit still draw.");
		}
	}
}
