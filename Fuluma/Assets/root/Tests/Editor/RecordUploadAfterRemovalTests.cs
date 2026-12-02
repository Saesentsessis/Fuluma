using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The constant-buffer path's record upload when the store shrank between a camera's culling and its upload.
	/// Needs a graphics device (the records go into constant buffers).
	/// </summary>
	public class RecordUploadAfterRemovalTests
	{
		private const int MaxLights = 65536;

		private LightStore _store;
		private GameObject _cameraObject;
		private Camera _camera;

		[SetUp]
		public void SetUp()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();
			_store = ScriptableObject.CreateInstance<LightStore>();
			_cameraObject = new GameObject("Fuluma Culling Test Camera") { hideFlags = HideFlags.HideAndDontSave };
			_camera = _cameraObject.AddComponent<Camera>();
			_camera.enabled = false;
			_camera.aspect = 1f;
			_camera.fieldOfView = 60f;
			_camera.nearClipPlane = 0.3f;
			_camera.farClipPlane = 400f;
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
		}

		[TearDown]
		public void TearDown()
		{
			if (_store != null)
				Object.DestroyImmediate(_store);
			if (_cameraObject != null)
				Object.DestroyImmediate(_cameraObject);
		}

		/// <summary>
		/// Culling is scheduled before URP's own culling and its result is uploaded when the first light pass runs; in
		/// between, game code can remove lights (the store waits for the culling job, then swaps the last light into the
		/// freed slot and shrinks). The culling result then still names indices past the end of the store. With structured
		/// buffers the GPU reads the mirror's old copy; with constant buffers the record gather reads the store itself on
		/// the CPU, so it must not read past the store's lists: no exception, no error in the log. Below and above one
		/// gather batch (run in place, or scheduled), removing one light and removing most of them.
		/// <para>Guards a job-safety exception (the Editor) or records built from freed or stale memory (a player) on
		/// OpenGL ES 3 class devices in the frame a visible light is removed: finding 8 of the test review.</para>
		/// </summary>
		[Test]
		public void RecordUpload_AfterLightsWereRemovedSinceCulling_StaysInsideTheStore([Values(false, true)] bool pointLights,
			[Values(40, 700)] int count, [Values(1, 3)] int keepOneIn)
		{
			var windows = FulumaSpotLightRenderPass.ConstantWindows(large: false, alignmentBytes: 256);
			var handles = new List<LightHandle>();
			for (var i = 0; i < count; i++)
			{
				// A grid straight ahead: every light visible.
				var position = new Vector3(i % 20 - 9.5f, i / 20 % 20 - 9.5f, 30f + i / 400 * 5f) * 0.5f + new Vector3(0f, 0f, 15f);
				handles.Add(pointLights
					? _store.AddPointLight((Unity.Mathematics.float3)position, PointLightData.Default)
					: _store.AddSpotLight(new Placement { Position = position, Rotation = Quaternion.identity }, SpotLightData.Default));
			}

			void RemoveSome()
			{
				// keepOneIn 1: only the first light goes (the last one moves into its slot). Else two of every three.
				for (var i = 0; i < count; i++)
				{
					if (keepOneIn == 1 ? i == 0 : i % keepOneIn != 0)
						Assert.IsTrue(_store.Remove(handles[i]));
				}
			}

			if (pointLights)
			{
				var lods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
				Object.DestroyImmediate(lods.Mesh);
				var camera = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, false,
					_camera.nearClipPlane, lods.ScreenSizes, lods.Inflations);
				var culler = new PointLightCuller();
				try
				{
					// The frame's GPU upload reads the store before any culling (LightGpuMirror.Upload).
					_store.BeginFrameUse();
					culler.Schedule(_store, camera, _store.StaticPointLightCount, 0);
					RemoveSome();
					culler.Complete(MaxLights);
					Assert.AreEqual(count, culler.Visible, "Culling saw every light (it ran before the removal).");
					Assert.Less(_store.StaticPointLightCount, count);
					Assert.DoesNotThrow(() => culler.UploadRecords(_store, false, windows), "The record upload after the removal.");

					// Deferred: the lights stay in the arrays this frame and leave them at the next frame's upload.
					Assert.Greater(_store.PendingLightRemovals, 0, "The removals waited for the next frame.");
					_store.ForgetUploadFrame();
					_store.BeginFrameUse();
					Assert.AreEqual(0, _store.PendingLightRemovals, "The next frame carried them out.");
					Assert.AreEqual(_store.StaticPointLightCount, _store.GetPointLights(LightTransformMode.Static).Length);
				}
				finally
				{
					culler.Dispose();
				}
			}
			else
			{
				var lods = SpotLightProxyMeshBuilder.CreateLods(null);
				Object.DestroyImmediate(lods.Mesh);
				var camera = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, false,
					_camera.nearClipPlane, lods.ScreenSizes, lods.Shapes);
				var culler = new SpotLightCuller();
				try
				{
					// The frame's GPU upload reads the store before any culling (LightGpuMirror.Upload).
					_store.BeginFrameUse();
					culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0);
					RemoveSome();
					culler.Complete(MaxLights);
					Assert.AreEqual(count, culler.Visible, "Culling saw every light (it ran before the removal).");
					Assert.Less(_store.StaticSpotLightCount, count);
					Assert.DoesNotThrow(() => culler.UploadRecords(_store, false, windows), "The record upload after the removal.");

					// Deferred: the lights stay in the arrays this frame and leave them at the next frame's upload.
					Assert.Greater(_store.PendingLightRemovals, 0, "The removals waited for the next frame.");
					_store.ForgetUploadFrame();
					_store.BeginFrameUse();
					Assert.AreEqual(0, _store.PendingLightRemovals, "The next frame carried them out.");
					Assert.AreEqual(_store.StaticSpotLightCount, _store.GetSpotLights(LightTransformMode.Static).Length);
				}
				finally
				{
					culler.Dispose();
				}
			}

			LogAssert.NoUnexpectedReceived();
		}
	}
}
