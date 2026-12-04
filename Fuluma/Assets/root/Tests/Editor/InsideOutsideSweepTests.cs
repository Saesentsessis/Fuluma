using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// A camera moving in small steps from outside a light into it, rendered at every step: the picture-level check of the
	/// switch between the outside pass (proxy front faces, depth-tested, no near-plane fade) and the inside pass (back
	/// faces, with the fade). The switch itself must not show: the total glow has to continue across it the way it
	/// changes on either side. Needs a graphics device.
	/// <para>Meant to guard the two bugs reported on the switch: a hole where the near plane cut a proxy still in the
	/// outside pass (2026-11-18), and the near-plane fade popping in when the pass changed (2026-11-20, a jump of about 3%
	/// of the glow, verified by hand with a sweep like this one). <c>SpotLightCullingTests.Culling_OutsideLights_NeverReachTheNearPlane</c>
	/// checks the same rule geometrically; this one checks what is drawn. Measured on 2026-12-02 by breaking the code on
	/// purpose: it catches a 3-segment LOD that never switches (bug A). Culling without the near-fade padding is
	/// caught only by <c>Render_CameraSweepAtAThinCone_FadeDoesNotPop</c> (a 38% drop of the glow at the switch, against
	/// 0.04% with the padding); in the other views the switch only moves closer and the glow stays continuous within
	/// 0.2%, because the proxy's back faces, whose depth the fade reads, are far behind the fade zone there.</para>
	/// </summary>
	public class InsideOutsideSweepTests
	{
		private const int Size = 128;

		/// <summary>
		/// Camera step around the switch, where the glow's continuity is checked.
		/// </summary>
		private const float FineStep = 0.05f;

		/// <summary>
		/// Camera step over the rest of the sweep, which only has to find the switch and show the light never leaves the
		/// inside pass.
		/// </summary>
		private const float CoarseStep = 0.2f;

		/// <summary>
		/// The glow may change across the switch by this many times the largest second difference of the steps next to it
		/// (how much the step-to-step change itself varies there)...
		/// </summary>
		private const double NeighbourFactor = 4.0;

		/// <summary>
		/// ...plus this fraction of the glow, for the picture's own noise (pixels entering and leaving the lit region as
		/// the camera moves). Measured on 2026-12-01 at 128 x 128 (RTX 3060, D3D12; the "SWEEP" log lines): where the
		/// switch is seamless the second difference at the switch was 0.00 to 0.20% of the glow and never above the
		/// steps' next to it (0.00 to 0.61%). The fade popping in was a jump of about 3%.
		/// </summary>
		private const double NoiseFraction = 2e-3;

		/// <summary>
		/// Renders the scene from points on the line toward <paramref name="target"/> (along +z), <paramref name="from"/>
		/// units away down to <paramref name="to"/>, and checks the glow across the outside-to-inside switch.
		/// </summary>
		/// <param name="insideLights">How many lights the last render drew in the inside pass.</param>
		private static void Sweep(RenderScene scene, Vector3 target, float from, float to, bool orthographic,
			System.Func<int> insideLights, string label, float orthographicSize = 4f)
		{
			var glow = new List<double>();
			var inside = new List<bool>();
			var distances = new List<float>();

			void RenderAt(float distance)
			{
				var position = target - Vector3.forward * distance;
				if (orthographic)
					scene.SetOrthographicCamera(position, target, orthographicSize);
				else
					scene.SetCamera(position, target);

				var drawnInside = false;
				var picture = scene.RenderLightContribution(() => drawnInside = insideLights() > 0);
				Assert.AreEqual(0, picture.BadPixelCount, $"{label}: NaN, infinite or negative pixels at distance {distance}.");

				glow.Add(PictureComparison.TotalGlow(picture));
				inside.Add(drawnInside);
				distances.Add(distance);
			}

			// Coarse steps over the whole sweep: the light starts outside, switches once and never goes back. (Rendering the
			// whole sweep at the fine step took 2.6 times the renders; with bug A back (2026-12-02) both failed the same
			// cases with the same message.)
			var coarseInside = new List<bool>();
			var coarseDistances = new List<float>();
			for (var distance = from; distance >= to - 1e-4f; distance -= CoarseStep)
			{
				RenderAt(distance);
				coarseInside.Add(inside[inside.Count - 1]);
				coarseDistances.Add(distance);
			}

			var coarseSwitch = coarseInside.IndexOf(true);
			Assert.IsFalse(coarseInside[0], $"{label}: the sweep should start with the light in the outside pass.");
			Assert.Greater(coarseSwitch, 1, $"{label}: the light should move to the inside pass during the sweep, after a few steps.");
			Assert.LessOrEqual(coarseSwitch, coarseInside.Count - 3, $"{label}: the sweep should go on for a few steps after the switch.");
			for (var i = coarseSwitch; i < coarseInside.Count; i++)
				Assert.IsTrue(coarseInside[i], $"{label}: the light left the inside pass while the camera moved in (distance {coarseDistances[i]}).");

			// Fine steps across the coarse step that switched, five fine steps beyond it on either side: the second
			// differences below need four steps on each side of the switch.
			glow.Clear();
			inside.Clear();
			distances.Clear();
			var fineFrom = coarseDistances[coarseSwitch - 1] + 5f * FineStep;
			var fineTo = coarseDistances[coarseSwitch] - 5f * FineStep;
			for (var distance = fineFrom; distance >= fineTo - 1e-4f; distance -= FineStep)
				RenderAt(distance);

			// The step at which the light moved to the inside pass (it never moves back).
			var switchStep = -1;
			for (var i = 1; i < inside.Count; i++)
			{
				if (inside[i] == inside[i - 1])
					continue;

				Assert.IsTrue(inside[i], $"{label}: the light left the inside pass while the camera moved in (distance {distances[i]}).");
				Assert.AreEqual(-1, switchStep, $"{label}: the light changed pass twice.");
				switchStep = i;
			}

			LogSeries(label, distances, glow, inside, switchStep);
			Assert.IsFalse(inside[0], $"{label}: the sweep should start with the light in the outside pass.");
			Assert.Greater(switchStep, 4, $"{label}: the light should move to the inside pass during the sweep, after a few steps.");
			Assert.Less(switchStep, glow.Count - 5, $"{label}: the sweep should go on for a few steps after the switch.");
			Assert.Greater(glow[switchStep], 1.0, $"{label}: the light should glow at the switch.");

			// Second differences: how much the step-to-step change varies. Around the switch (the two that involve the step
			// across it) against its neighbourhood (the three on either side that don't).
			double SecondDifference(int i) => math.abs(glow[i + 1] - 2.0 * glow[i] + glow[i - 1]);

			var atSwitch = math.max(SecondDifference(switchStep - 1), SecondDifference(switchStep));
			var nearby = 0.0;
			for (var i = switchStep - 4; i <= switchStep + 3; i++)
			{
				if (i != switchStep - 1 && i != switchStep)
					nearby = math.max(nearby, SecondDifference(i));
			}

			var allowed = NeighbourFactor * nearby + NoiseFraction * glow[switchStep];
			TestContext.WriteLine($"SWEEP {label}: switch at distance {distances[switchStep]:F2} (glow {glow[switchStep]:F2}); second " +
			                      $"difference at the switch {atSwitch / glow[switchStep]:P3} of the glow, next to it " +
			                      $"{nearby / glow[switchStep]:P3}, allowed {allowed / glow[switchStep]:P3}");
			Assert.LessOrEqual(atSwitch, allowed,
				$"{label}: the glow jumps where the light moves to the inside pass (distance {distances[switchStep]}): " +
				$"{atSwitch / glow[switchStep]:P2} of the glow, against {nearby / glow[switchStep]:P2} on the steps next to it.");
		}

		private static void LogSeries(string label, List<float> distances, List<double> glow, List<bool> inside, int switchStep)
		{
			var series = new StringBuilder($"SWEEP {label} series (distance: glow, * = inside pass):");
			for (var i = 0; i < glow.Count; i++)
			{
				// Every fourth step, and every step around the switch.
				if (i % 4 != 0 && (switchStep < 0 || math.abs(i - switchStep) > 4))
					continue;

				series.Append($" {distances[i]:F2}: {glow[i]:F2}{(inside[i] ? "*" : "")};");
			}

			TestContext.WriteLine(series.ToString());
		}

		/// <summary>
		/// A spot light across the view, the camera approaching the middle of its axis from the side until it is inside
		/// the cone.
		/// </summary>
		[TestCase(ProxyKind.BuiltIn, false, false)]
		[TestCase(ProxyKind.BuiltIn, false, true)]
		[TestCase(ProxyKind.BuiltIn, true, false)]
		[TestCase(ProxyKind.BuiltIn, true, true)]
		[TestCase(ProxyKind.Coarse, false, false)]
		[TestCase(ProxyKind.Coarse, false, true)]
		[TestCase(ProxyKind.Coarse, true, false)]
		[TestCase(ProxyKind.Coarse, true, true)]
		[TestCase(ProxyKind.Fast, false, true)]
		public void Render_CameraSweepIntoASpotLight_GlowChangesContinuously(ProxyKind proxy, bool orthographic, bool nearPlaneFade)
		{
			SpotLightProxyArrayDescriptor descriptor = null;
			if (proxy != ProxyKind.BuiltIn)
			{
				descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
				descriptor.SetLods(new[]
				{
					proxy == ProxyKind.Coarse
						? new SpotLightProxyDescriptor(0f, 3)
						: new SpotLightProxyDescriptor(0f, LightQuality.Fast, 16, 12, 9, 7, 4)
				});
			}

			var scene = new RenderScene(size: Size);
			try
			{
				if (descriptor != null)
					scene.UseProxyDescriptor(descriptor);

				scene.UseNearPlaneFade(nearPlaneFade, 0.5f);

				var data = RenderScene.DefaultTestLight();
				data.Range = 4f;
				scene.AddLight(new Vector3(0f, 0f, 10f), Quaternion.LookRotation(Vector3.right), data);

				// Toward the point 2 units along the axis, down to 0.3 units from it. An orthographic camera starts farther away: it
				// counts as near the light as soon as its near plane is within the proxy's radius of the apex.
				var target = new Vector3(2f, 0f, 10f);
				Sweep(scene, target, from: orthographic ? 7f : 4f, to: 0.3f, orthographic,
					() => scene.Feature.SpotLightRenderPass.Culler.InsideDraw(LightTransformMode.Static).length,
					$"spot {proxy}, orthographic {orthographic}, fade {nearPlaneFade}");
			}
			finally
			{
				scene.Dispose();
				if (descriptor != null)
					Object.DestroyImmediate(descriptor);
			}
		}

		/// <summary>
		/// The view where the near-plane fade would pop: a narrow cone seen from the side with a long fade distance, the
		/// camera moving straight at the cone. The inside pass draws the proxy's back faces and the fade reads their
		/// depth; where the cone is thinner than the fade distance (here 1.6 units against 2), those back faces are
		/// inside the fade zone as soon as the near plane touches the proxy, so a switch at that moment would dim all the
		/// glow in view at once. Culling pads the near region by the fade distance so that the switch happens earlier,
		/// while the fade is still 1 everywhere.
		/// </summary>
		[Test]
		public void Render_CameraSweepAtAThinCone_FadeDoesNotPop()
		{
			using var scene = new RenderScene(size: Size);
			scene.UseNearPlaneFade(true, 2f);

			var data = RenderScene.DefaultTestLight();
			data.Range = 8f;
			data.InnerAngleDegrees = 10f;
			data.OuterAngleDegrees = 20f;
			scene.AddLight(new Vector3(0f, 0f, 10f), Quaternion.LookRotation(Vector3.right), data);

			// Toward the axis 4.5 units from the apex, where the cone is 1.6 units thick.
			var target = new Vector3(4.5f, 0f, 10f);
			Sweep(scene, target, from: 6f, to: 0.2f, orthographic: false,
				() => scene.Feature.SpotLightRenderPass.Culler.InsideDraw(LightTransformMode.Static).length,
				"thin cone, long fade");
		}

		/// <summary>
		/// A point light straight ahead, the camera approaching its centre until it is well inside the range.
		/// </summary>
		[TestCase(false, false)]
		[TestCase(false, true)]
		[TestCase(true, false)]
		[TestCase(true, true)]
		public void Render_CameraSweepIntoAPointLight_GlowChangesContinuously(bool orthographic, bool nearPlaneFade)
		{
			using var scene = new RenderScene(size: Size);
			scene.UseNearPlaneFade(nearPlaneFade, 0.5f);

			var data = RenderScene.DefaultTestPointLight();
			data.Range = 3f;
			var center = new Vector3(0f, 0f, 10f);
			scene.AddPointLight(center, data);

			Sweep(scene, center, from: 5.5f, to: 1f, orthographic,
				() => scene.Feature.PointLightRenderPass.Culler.InsideDraw(LightTransformMode.Static).length,
				$"point, orthographic {orthographic}, fade {nearPlaneFade}");
		}

		public enum ProxyKind
		{
			/// <summary>The built-in LODs.</summary>
			BuiltIn,

			/// <summary>One LOD with a 3-segment rim and a one-point cap: the coarsest shape, inflated the most.</summary>
			Coarse,

			/// <summary>The built-in LOD 0's bands, shaded with the Fast quality.</summary>
			Fast
		}
	}
}
