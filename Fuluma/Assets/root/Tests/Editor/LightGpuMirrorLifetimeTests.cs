using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using TestData = Saesentsessis.Fuluma.Tests.Editor.Utils.TestData;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The GPU mirrors' registry around the two moments that break the usual acquire/release pairing: a release in the
	/// middle of a frame, and <c>ReleaseAll</c> (what a code reload calls). Needs a graphics device that draws fake
	/// lights.
	/// </summary>
	public class LightGpuMirrorLifetimeTests
	{
		private const int Size = 48;

		/// <summary>
		/// Largest difference between two pictures of the same scene drawn by rebuilt passes, as a fraction of the glow
		/// (measured elsewhere: none at all).
		/// </summary>
		private const double SamePictureTolerance = 1e-5;

		private LightStore _store;

		[SetUp]
		public void SetUp()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			_store = ScriptableObject.CreateInstance<LightStore>();
		}

		[TearDown]
		public void TearDown()
		{
			if (_store != null)
				Object.DestroyImmediate(_store);
		}

		/// <summary>
		/// URP rebuilds a renderer in the middle of a frame: it disposes the feature (whose passes release the store's
		/// mirror) and creates it again (new passes acquire it), after the frame's upload. A mirror released during a
		/// frame therefore stays registered until the frame ends: acquired again in the same frame it is the same
		/// instance, with this frame's data; released and not acquired again, it is removed when the frame's rendering
		/// ends. Both from inside <c>beginCameraRendering</c> of a real render.
		/// <para>Guards one black frame of fake lights whenever a renderer is rebuilt (a fresh mirror has uploaded
		/// nothing for the frame), and a mirror that is never freed after a mid-frame release.</para>
		/// </summary>
		[Test]
		public void Mirror_ReleasedDuringAFrame_IsKeptUntilTheFrameEnds_AndReacquiredAsTheSameInstance()
		{
			_store.AddSpotLight(TestData.StaticAt(1f), TestData.Spot(1f));
			var mirror = LightGpuMirror.Acquire(_store, 4, 4);
			var registered = LightGpuMirror.MirrorCount;

			using var scene = new RenderScene(size: Size);
			scene.AddPointLight(new Vector3(0f, 0f, 5f));
			// The scene's own feature holds its store's mirror; this test's mirror belongs to another store.
			scene.RenderLightContribution();
			Assert.AreEqual(registered, LightGpuMirror.MirrorCount);

			var step = 0;
			var countAfterRelease = -1;
			LightGpuMirror again = null;
			System.Exception thrown = null;

			void OnBeginCamera(ScriptableRenderContext context, Camera camera)
			{
				if (step == 0)
					return;

				try
				{
					var current = step;
					step = 0; // once per render pair
					mirror.Release();
					countAfterRelease = LightGpuMirror.MirrorCount;
					if (current == 1)
						again = LightGpuMirror.Acquire(_store, 4, 4);
				}
				catch (System.Exception exception)
				{
					thrown = exception;
				}
			}

			RenderPipelineManager.beginCameraRendering += OnBeginCamera;
			try
			{
				// Released and acquired again inside the frame.
				step = 1;
				scene.RenderLightContribution();
				Assert.IsNull(thrown, thrown?.ToString());
				Assert.AreEqual(registered, countAfterRelease, "Released during a frame: still registered.");
				Assert.AreSame(mirror, again, "Acquired again in the same frame: the same mirror, with this frame's data.");
				Assert.AreEqual(registered, LightGpuMirror.MirrorCount, "Still registered after the frame: it has a holder.");
				Assert.AreEqual(1, mirror.SpotLights.StaticCount, "And still usable.");

				// Released inside the frame, by its only holder.
				countAfterRelease = -1;
				step = 2;
				scene.RenderLightContribution();
				Assert.IsNull(thrown, thrown?.ToString());
				Assert.AreEqual(registered, countAfterRelease, "Released during a frame: kept until the frame ends.");
				Assert.AreEqual(registered - 1, LightGpuMirror.MirrorCount, "Removed once the frame's rendering ended.");

				var fresh = LightGpuMirror.Acquire(_store, 4, 4);
				Assert.AreNotSame(mirror, fresh, "After the frame, the store gets a new mirror.");
				fresh.Release();
				Assert.AreEqual(registered - 1, LightGpuMirror.MirrorCount, "Outside a frame a release removes the mirror at once.");

				// One more release of the removed mirror does nothing.
				Assert.DoesNotThrow(() => mirror.Release());
				Assert.AreEqual(registered - 1, LightGpuMirror.MirrorCount);
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
			}
		}

		/// <summary>
		/// <c>ReleaseAll</c> frees every mirror's GPU buffers whoever still holds a reference: it runs before a code
		/// reload, when the holders (render passes) are about to disappear without disposing anything. Called while the
		/// project's renderer feature and this test each hold a mirror: the registry is empty afterwards, a second call
		/// and the holders' late <c>Release</c> calls do nothing, a new acquire gives a new mirror, and once the feature
		/// has rebuilt its passes (as it does after a reload) it draws the same picture as before.
		/// <para>Guards leaked GPU buffers on every script recompile, an exception from a pass disposed after the reload
		/// released its mirror, and a renderer left drawing from freed buffers.</para>
		/// </summary>
		[Test]
		public void ReleaseAll_FreesEveryMirror_LateReleasesAreHarmless_AndRebuiltPassesDrawAgain()
		{
			using var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddPointLight(new Vector3(1.5f, 1f, 5f));
			scene.AddDynamicPointLight(new Vector3(-1f, 1f, 6f), RenderScene.DefaultTestPointLight());

			var before = scene.RenderLightContribution();
			Assert.Greater(PictureComparison.TotalGlow(before), 1.0);

			_store.AddSpotLight(TestData.StaticAt(1f), TestData.Spot(1f));
			var mine = LightGpuMirror.Acquire(_store, 4, 4);
			var featureMirror = feature.SpotLightRenderPass.Mirror;
			Assert.GreaterOrEqual(LightGpuMirror.MirrorCount, 2);

			try
			{
				LightGpuMirror.ReleaseAll();
				Assert.AreEqual(0, LightGpuMirror.MirrorCount, "Every mirror is gone, held or not.");
				Assert.DoesNotThrow(LightGpuMirror.ReleaseAll, "A second ReleaseAll.");

				// A holder that releases afterwards.
				Assert.DoesNotThrow(() => mine.Release());
				Assert.DoesNotThrow(() => mine.Release());
				Assert.AreEqual(0, LightGpuMirror.MirrorCount);

				// The store gets a new mirror, not the freed one.
				var fresh = LightGpuMirror.Acquire(_store, 4, 4);
				Assert.AreNotSame(mine, fresh);
				Assert.AreEqual(1, LightGpuMirror.MirrorCount);
				fresh.Upload();
				fresh.CompleteUploads();
				Assert.AreEqual(1, fresh.SpotLights.StaticCount, "The new mirror uploads the store from scratch.");
				fresh.Release();
				Assert.AreEqual(0, LightGpuMirror.MirrorCount);
			}
			finally
			{
				// What a reload does next: the feature builds new passes (the old ones release mirrors that are gone).
				feature.Create();
			}

			Assert.AreNotSame(featureMirror, feature.SpotLightRenderPass.Mirror, "The rebuilt passes hold a new mirror.");
			Assert.AreSame(feature.SpotLightRenderPass.Mirror, feature.PointLightRenderPass.Mirror);
			Assert.AreEqual(1, LightGpuMirror.MirrorCount, "One mirror again: the feature's.");

			var after = scene.RenderLightContribution();
			var difference = PictureComparison.RelativeDifference(before, after);
			TestContext.WriteLine($"RELEASE ALL picture differs by {difference:P4} after the passes were rebuilt");
			Assert.AreEqual(0, after.BadPixelCount);
			Assert.Less(difference, SamePictureTolerance, "The rebuilt passes draw what the old ones drew.");
			LogAssert.NoUnexpectedReceived();
		}
	}
}
