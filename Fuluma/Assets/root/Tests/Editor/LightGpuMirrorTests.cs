using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Core.Lifecycle;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;
// Only the attribute: UnityEngine.TestTools has a TestData of its own.
using UnityTestAttribute = UnityEngine.TestTools.UnityTestAttribute;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Reads GPU buffers back, so these need a real graphics device: run without <c>-nographics</c>.
	/// </summary>
	public class LightGpuMirrorTests
	{
		private const float Tolerance = 1e-4f;

		/// <summary>
		/// Every store operation, with more adds than removals, most lights static spot lights and the clears rare: the
		/// store fills up to the fuzzer's limits (120 lights, 40 boxes), which takes that pool and the boxes past the
		/// mirror's first capacities (64 lights per pool, 16 boxes).
		/// </summary>
		private static readonly (LightStoreFuzzer.Operation operation, int weight)[] MirrorMix =
		{
			(LightStoreFuzzer.Operation.AddStaticSpot, 225), (LightStoreFuzzer.Operation.AddDynamicSpot, 25),
			(LightStoreFuzzer.Operation.AddStaticPoint, 25), (LightStoreFuzzer.Operation.AddDynamicPoint, 25),
			(LightStoreFuzzer.Operation.RemoveLight, 60), (LightStoreFuzzer.Operation.SetLightData, 50),
			(LightStoreFuzzer.Operation.SetLightPlacement, 40), (LightStoreFuzzer.Operation.MoveLightsInABatch, 20),
			(LightStoreFuzzer.Operation.MoveDynamicLights, 30), (LightStoreFuzzer.Operation.SyncDynamicLights, 10),
			(LightStoreFuzzer.Operation.AddStaticBox, 80), (LightStoreFuzzer.Operation.AddDynamicBox, 30),
			(LightStoreFuzzer.Operation.RemoveBox, 40), (LightStoreFuzzer.Operation.SetBoxShape, 20),
			(LightStoreFuzzer.Operation.SetBoxPlacement, 20), (LightStoreFuzzer.Operation.MoveAndSyncDynamicBoxes, 15),
			(LightStoreFuzzer.Operation.SetLightBoxes, 70), (LightStoreFuzzer.Operation.ClearSpotLights, 1),
			(LightStoreFuzzer.Operation.ClearPointLights, 1), (LightStoreFuzzer.Operation.ClearBoxes, 1),
			(LightStoreFuzzer.Operation.ClearEverything, 1)
		};

		private static T[] Read<T>(GraphicsBuffer buffer, int count) where T : struct
		{
			var result = new T[count];
			buffer.GetData(result, 0, 0, count);
			return result;
		}

		private static PointLightData Point(float range) => new()
		{
			Color = new Color32(255, 255, 255, 255),
			Intensity = 1f,
			Range = range
		};

		/// <summary>
		/// The first <c>expected.Length</c> elements of the buffer are byte for byte the store's.
		/// </summary>
		private static void AssertSameBytes<T>(NativeArray<T> expected, GraphicsBuffer buffer, string what) where T : unmanaged
		{
			var count = expected.Length;
			if (count == 0)
				return;

			var size = UnsafeUtility.SizeOf<T>();
			Assert.IsNotNull(buffer, $"{what}: no buffer.");
			Assert.AreEqual(size, buffer.stride, $"{what}: stride.");
			Assert.GreaterOrEqual(buffer.count, count, $"{what}: capacity.");

			var gpu = new NativeArray<T>(Read<T>(buffer, count), Allocator.Temp);
			var gpuBytes = gpu.Reinterpret<byte>(size);
			var storeBytes = expected.Reinterpret<byte>(size);

			for (var i = 0; i < gpuBytes.Length; i++)
			{
				if (gpuBytes[i] != storeBytes[i])
					Assert.Fail($"{what}: element {i / size} of {count} on the GPU isn't the store's (byte {i % size} differs).");
			}

			gpu.Dispose();
		}

		private readonly List<Object> _created = new();
		private LightStore _store;
		private LightGpuMirror _mirror;

		[SetUp]
		public void SetUp()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();

			_store = Track(ScriptableObject.CreateInstance<LightStore>());
			_mirror = LightGpuMirror.Acquire(_store, 4, 4);
		}

		[TearDown]
		public void TearDown()
		{
			_mirror?.Release();
			_mirror = null;

			for (var i = _created.Count - 1; i >= 0; i--)
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);

			_created.Clear();
		}

		[Test]
		public void Acquire_SameStore_SharesOneMirror_ReleasedByLastUser()
		{
			var before = LightGpuMirror.MirrorCount;
			var second = LightGpuMirror.Acquire(_store, 4, 4);

			Assert.AreSame(_mirror, second);
			Assert.AreEqual(before, LightGpuMirror.MirrorCount);

			second.Release();
			Assert.AreEqual(before, LightGpuMirror.MirrorCount, "One user is left.");

			_mirror.Release();
			_mirror = null;
			Assert.AreEqual(before - 1, LightGpuMirror.MirrorCount);
		}

		[Test]
		public void Upload_Static_MatchesStore()
		{
			for (var i = 0; i < 5; i++)
				_store.AddSpotLight(TestData.StaticAt(i), TestData.Spot(i + 1f));

			_mirror.Upload();

			Assert.AreEqual(5, _mirror.SpotLights.StaticCount);
			var transforms = Read<PackedTransformData>(_mirror.SpotLights.StaticTransforms, 5);
			var lights = Read<PackedSpotLightData>(_mirror.SpotLights.StaticLights, 5);

			for (var i = 0; i < 5; i++)
			{
				Assert.AreEqual(i, transforms[i].Position.x, Tolerance);
				Assert.AreEqual(i + 1f, lights[i].Range, Tolerance);
			}
		}

		[Test]
		public void Upload_Static_SendsOnlyTheDirtyRange()
		{
			var handles = new LightHandle[4];
			for (var i = 0; i < handles.Length; i++)
				handles[i] = _store.AddSpotLight(TestData.StaticAt(i), TestData.Spot(i + 1f));

			_mirror.Upload();

			// Plant a marker on the GPU that a full upload would overwrite.
			var marker = new[] { new PackedSpotLightData { Range = -99f } };
			_mirror.SpotLights.StaticLights.SetData(marker, 0, 0, 1);

			_store.SetSpotLight(handles[2], TestData.Spot(42f));
			_mirror.Upload();

			var lights = Read<PackedSpotLightData>(_mirror.SpotLights.StaticLights, 4);
			Assert.AreEqual(-99f, lights[0].Range, Tolerance, "Slot 0 was not dirty and must not be re-uploaded.");
			Assert.AreEqual(42f, lights[2].Range, Tolerance);
		}

		[Test]
		public void Upload_Static_GrowsBuffers_AndKeepsAllData()
		{
			var initialCapacity = _mirror.SpotLights.StaticLights.count;
			var count = initialCapacity + 5;

			for (var i = 0; i < count; i++)
				_store.AddSpotLight(TestData.StaticAt(i), TestData.Spot(i));

			_mirror.Upload();

			Assert.GreaterOrEqual(_mirror.SpotLights.StaticLights.count, count);
			var lights = Read<PackedSpotLightData>(_mirror.SpotLights.StaticLights, count);
			for (var i = 0; i < count; i++)
				Assert.AreEqual(i, lights[i].Range, Tolerance);
		}

		[Test]
		public void Upload_Dynamic_CopiesCurrentTransforms_AndLightData()
		{
			var t = Track(new GameObject()).transform;
			_store.AddSpotLight(t, TestData.Spot(3f));
			t.position = new Vector3(7f, 8f, 9f);

			_mirror.Upload();
			_mirror.CompleteUploads();

			Assert.AreEqual(1, _mirror.SpotLights.DynamicCount);
			var transforms = Read<PackedTransformData>(_mirror.SpotLights.DynamicTransforms, 1);
			Assert.AreEqual(7f, transforms[0].Position.x, Tolerance);
			Assert.AreEqual(8f, transforms[0].Position.y, Tolerance);
			Assert.AreEqual(9f, transforms[0].Position.z, Tolerance);
			Assert.AreEqual(3f, Read<PackedSpotLightData>(_mirror.SpotLights.DynamicLights, 1)[0].Range, Tolerance);
		}

		/// <summary>
		/// With a one-buffer ring the dynamic transforms are rewritten into the same buffer every frame. A real frame passes
		/// between the two uploads: on D3D12 in the interactive Editor a second locked write to the same buffer within one
		/// Unity frame doesn't reach that frame's readback (measured 2026-12-04: the guards were reset and the second upload
		/// ran, yet the first upload's data came back; batch mode applied it at once). The mirror itself writes a ring at
		/// most once per frame. The guards are still forgotten, for batch runs where the frame count may not advance.
		/// </summary>
		[UnityTest]
		public IEnumerator Upload_Dynamic_WithOneRingBuffer_RewritesTheSameBufferEveryFrame()
		{
			var store = Track(ScriptableObject.CreateInstance<LightStore>());
			var mirror = LightGpuMirror.Acquire(store, 4, 4, ringLength: 1);

			try
			{
				var t = Track(new GameObject()).transform;
				store.AddSpotLight(t, TestData.Spot(1f));

				mirror.Upload();
				mirror.CompleteUploads();
				var buffer = mirror.SpotLights.DynamicTransforms;

				var firstFrame = mirror.SpotLights.LastTransformFrame;
				t.position = new Vector3(5f, 0f, 0f);
				yield return null;
				LightGpuMirror.ForgetFrameGuardsForTests(); // the next frame, also where the frame count doesn't advance
				var forgotten = mirror.SpotLights.LastTransformFrame;
				mirror.Upload();
				mirror.CompleteUploads();

				Assert.AreSame(buffer, mirror.SpotLights.DynamicTransforms, "One buffer: no rotation.");
				Assert.AreEqual(5f, Read<PackedTransformData>(mirror.SpotLights.DynamicTransforms, 1)[0].Position.x, Tolerance,
					$"Frame {Time.frameCount}: transforms written at frame {firstFrame}, guard after forgetting {forgotten}, " +
					$"then {mirror.SpotLights.LastTransformFrame}; dynamic count {mirror.SpotLights.DynamicCount}, " +
					$"store dynamic {store.DynamicSpotLightCount}, graphics {SystemInfo.graphicsDeviceType}.");
			}
			finally
			{
				mirror.Release();
			}
		}

		[Test]
		public void Upload_Dynamic_TransformsWrittenOncePerFrame()
		{
			var t = Track(new GameObject()).transform;
			_store.AddSpotLight(t, TestData.Spot(1f));

			_mirror.Upload();
			_mirror.CompleteUploads();
			var buffer = _mirror.SpotLights.DynamicTransforms;

			t.position = new Vector3(5f, 0f, 0f);
			_mirror.Upload(); // same frame: the ring must not advance
			_mirror.CompleteUploads();

			Assert.AreSame(buffer, _mirror.SpotLights.DynamicTransforms);
			Assert.AreEqual(0f, Read<PackedTransformData>(buffer, 1)[0].Position.x, Tolerance);
		}

		[Test]
		public void Upload_AfterStoreRelease_DrawsNothing_ThenFullyReuploads()
		{
			_store.AddSpotLight(TestData.StaticAt(1f), TestData.Spot(1f));
			_mirror.Upload();

			FulumaLifecycle.OnLeavingMode();
			_mirror.Upload();
			Assert.AreEqual(0, _mirror.SpotLights.StaticCount);

			_store.AddSpotLight(TestData.StaticAt(2f), TestData.Spot(2f));
			_mirror.Upload();
			Assert.AreEqual(1, _mirror.SpotLights.StaticCount);
			Assert.AreEqual(2f, Read<PackedSpotLightData>(_mirror.SpotLights.StaticLights, 1)[0].Range, Tolerance);
		}

		[Test]
		public void RemovingDynamicLight_WhileCopyIsPending_IsSafe()
		{
			var a = _store.AddSpotLight(Track(new GameObject()).transform, TestData.Spot(1f));
			_store.AddSpotLight(Track(new GameObject()).transform, TestData.Spot(2f));

			_mirror.Upload(); // copy job in flight, ring buffer locked

			Assert.IsTrue(_store.Remove(a), "The store must wait for the copy before compacting.");
			_mirror.CompleteUploads();
		}

		// ---------- Clip boxes ----------

		[Test]
		public void Upload_DynamicClipBoxes_ComeFromTheRing_WithEveryBox()
		{
			var shape = new ClipBoxData { Size = new Vector3(2f, 4f, 6f) };
			_store.AddClipBox(new Placement { Position = new Vector3(1f, 0f, 0f), Rotation = Quaternion.identity }, shape);
			var t = Track(new GameObject()).transform;
			_store.AddClipBox(t, shape);
			t.position = new Vector3(0f, 5f, 0f); // after registration: the per-frame packing picks it up

			_mirror.Upload();
			Assert.IsTrue(_mirror.ClipBoxes.FromRing, "A store with dynamic boxes uploads them through the ring.");
			_mirror.CompleteUploads();

			// Index 0 is the store's reserved empty box; the two boxes follow it.
			var boxes = Read<PackedClipBoxData>(_mirror.ClipBoxes.Buffer, 3);
			Assert.AreEqual(default(PackedClipBoxData), boxes[0], "The reserved empty box is copied too.");
			Assert.IsTrue(boxes[1].Contains(new Unity.Mathematics.float3(1f, 1.5f, 2.5f)), "The static box is copied too.");
			Assert.IsFalse(boxes[1].Contains(new Unity.Mathematics.float3(1f, 2.5f, 0f)));
			Assert.IsTrue(boxes[2].Contains(new Unity.Mathematics.float3(0f, 6.5f, 0f)), "The dynamic box follows its transform.");
			Assert.IsFalse(boxes[2].Contains(new Unity.Mathematics.float3(0f, 0f, 0f)));

			var buffer = _mirror.ClipBoxes.Buffer;
			_mirror.Upload(); // same frame: the ring must not advance
			_mirror.CompleteUploads();
			Assert.AreSame(buffer, _mirror.ClipBoxes.Buffer);
		}

		[Test]
		public void Upload_LastDynamicClipBoxRemoved_GoesBackToChangedRangeUploads()
		{
			var shape = new ClipBoxData { Size = new Vector3(2f, 2f, 2f) };
			_store.AddClipBox(new Placement { Position = new Vector3(3f, 0f, 0f), Rotation = Quaternion.identity }, shape);
			var dynamicBox = _store.AddClipBox(Track(new GameObject()).transform, shape);

			_mirror.Upload();
			_mirror.CompleteUploads();
			Assert.IsTrue(_mirror.ClipBoxes.FromRing);

			Assert.IsTrue(_store.Remove(dynamicBox));
			_mirror.Upload();
			_mirror.CompleteUploads();

			Assert.IsFalse(_mirror.ClipBoxes.FromRing, "Static boxes only: back to SetData.");
			Assert.IsTrue(Read<PackedClipBoxData>(_mirror.ClipBoxes.Buffer, 2)[1].Contains(new Unity.Mathematics.float3(3.5f, 0f, 0f)));
		}

		[Test]
		public void ChangingClipBoxes_WhileCopyIsPending_IsSafe()
		{
			var shape = new ClipBoxData { Size = Vector3.one };
			var a = _store.AddClipBox(Track(new GameObject()).transform, shape);
			_store.AddClipBox(Track(new GameObject()).transform, shape);

			_mirror.Upload(); // packing and copy in flight, ring buffer locked

			Assert.IsTrue(_store.SetClipBoxShape(a, new ClipBoxData { Size = Vector3.one * 2f }), "The store must wait for the copy.");
			Assert.IsTrue(_store.Remove(a));
			_store.AddClipBox(new Placement { Rotation = Quaternion.identity }, shape);
			_mirror.CompleteUploads();
		}

		// ---------- Point lights ----------

		[Test]
		public void PointLights_Static_UploadPositionRangeAndData_ThenOnlyChanges()
		{
			var handles = new LightHandle[4];
			for (var i = 0; i < handles.Length; i++)
				handles[i] = _store.AddPointLight(new Unity.Mathematics.float3(i, 0f, 0f), Point(i + 1f));

			_mirror.Upload();

			Assert.AreEqual(4, _mirror.PointLights.StaticCount);
			Assert.AreEqual(0, _mirror.SpotLights.StaticCount, "Point lights are not spot lights.");
			var transforms = Read<PackedPointTransformData>(_mirror.PointLights.StaticTransforms, 4);
			for (var i = 0; i < 4; i++)
			{
				Assert.AreEqual(i, transforms[i].Position.x, Tolerance);
				Assert.AreEqual(i + 1f, transforms[i].Range, Tolerance);
			}

			// Overwrite light 0 on the GPU: an upload that only sends the changed light 2 leaves it alone.
			var marker = new[] { new PackedPointTransformData { Range = -1f } };
			_mirror.PointLights.StaticTransforms.SetData(marker, 0, 0, 1);
			_store.SetPointLight(handles[2], Point(9f));
			_mirror.Upload();

			transforms = Read<PackedPointTransformData>(_mirror.PointLights.StaticTransforms, 4);
			Assert.AreEqual(-1f, transforms[0].Range, "Light 0 was not changed, so not uploaded again.");
			Assert.AreEqual(9f, transforms[2].Range, Tolerance, "The range lives in the transform record.");
		}

		[Test]
		public void PointLights_Dynamic_CopyCurrentPositions_KeepingRanges()
		{
			var t = Track(new GameObject()).transform;
			_store.AddPointLight(t, Point(3f));
			t.position = new Vector3(7f, 8f, 9f);

			_mirror.Upload();
			_mirror.CompleteUploads();

			Assert.AreEqual(1, _mirror.PointLights.DynamicCount);
			var transforms = Read<PackedPointTransformData>(_mirror.PointLights.DynamicTransforms, 1);
			Assert.AreEqual(7f, transforms[0].Position.x, Tolerance);
			Assert.AreEqual(8f, transforms[0].Position.y, Tolerance);
			Assert.AreEqual(9f, transforms[0].Position.z, Tolerance);
			Assert.AreEqual(3f, transforms[0].Range, Tolerance);
			Assert.AreEqual(1f, (float)Read<PackedPointLightData>(_mirror.PointLights.DynamicLights, 1)[0].Intensity, Tolerance);
		}

		[Test]
		public void PointLights_Grow_PastInitialCapacity_AndUploadClipBoxReferences()
		{
			var count = _mirror.PointLights.StaticLights.count + 3;
			var box = _store.AddClipBox(new Placement { Rotation = Quaternion.identity }, new ClipBoxData { Size = Vector3.one });
			LightHandle last = default;
			for (var i = 0; i < count; i++)
				last = _store.AddPointLight(new Unity.Mathematics.float3(i, 0f, 0f), Point(1f));

			_store.SetClipBoxes(last, new[] { new ClipBoxReference(box, ClipBoxRole.Keep) });
			_mirror.Upload();

			Assert.GreaterOrEqual(_mirror.PointLights.StaticLights.count, count);
			Assert.AreEqual(count - 1f, Read<PackedPointTransformData>(_mirror.PointLights.StaticTransforms, count)[count - 1].Position.x, Tolerance);

			var references = Read<PackedClipBoxReferences>(_mirror.PointLights.StaticClipBoxReferences, count);
			Assert.AreNotEqual(PackedClipBoxReferences.Empty, references[count - 1]);
			Assert.AreEqual(PackedClipBoxReferences.Empty, references[0]);
			Assert.IsTrue(_mirror.ClipBoxes.Active);
		}

		// ---------- Rings, frames and mirror lifetime ----------

		/// <summary>
		/// The dynamic transforms are written once per frame into a ring buffer sized for the lights of that moment. A
		/// dynamic light added later in the same frame (after the frame's first render, between two cameras) has no
		/// transform in that buffer: the mirror must go on reporting the count it wrote, so nothing draws from unwritten
		/// memory, while the light data buffers already hold the new light; the next frame has everything. A removal
		/// later in the frame must not throw and must be right from the next frame on.
		/// <para>Guards a light drawn at whatever the ring buffer held two frames ago (or at garbage) in the frame it
		/// was added.</para>
		/// </summary>
		[Test]
		public void Upload_DynamicCountChangingInsideAFrame_DrawsOnlyWrittenTransforms([Values(false, true)] bool pointLights)
		{
			var first = Track(new GameObject()).transform;
			first.position = new Vector3(1f, 0f, 0f);
			var second = Track(new GameObject()).transform;
			second.position = new Vector3(2f, 0f, 0f);

			LightHandle Add(Transform transform, float range) => pointLights
				? _store.AddPointLight(transform, Point(range))
				: _store.AddSpotLight(transform, TestData.Spot(range));

			int MirrorCount() => pointLights ? _mirror.PointLights.DynamicCount : _mirror.SpotLights.DynamicCount;
			GraphicsBuffer Ring() => pointLights ? _mirror.PointLights.DynamicTransforms : _mirror.SpotLights.DynamicTransforms;
			float RingX(int index) => pointLights
				? Read<PackedPointTransformData>(Ring(), index + 1)[index].Position.x
				: Read<PackedTransformData>(Ring(), index + 1)[index].Position.x;

			var firstLight = Add(first, 1f);
			_mirror.Upload();
			_mirror.CompleteUploads();
			Assert.AreEqual(1, MirrorCount());
			var frameBuffer = Ring();

			// Later in the same frame: one more dynamic light.
			Add(second, 2f);
			_mirror.Upload();
			_mirror.CompleteUploads();
			Assert.AreSame(frameBuffer, Ring(), "The ring doesn't advance within a frame.");
			Assert.AreEqual(1, MirrorCount(), "The new light has no transform in this frame's buffer: it isn't counted yet.");
			Assert.AreEqual(1f, RingX(0), Tolerance, "The first light's transform is untouched.");

			// The next frame has both.
			LightGpuMirror.ForgetFrameGuardsForTests();
			_mirror.Upload();
			_mirror.CompleteUploads();
			Assert.AreEqual(2, MirrorCount());
			Assert.AreEqual(1f, RingX(0), Tolerance);
			Assert.AreEqual(2f, RingX(1), Tolerance);

			// A removal later in a frame: no error, and right from the next frame on (the last light took the gap).
			Assert.IsTrue(_store.Remove(firstLight));
			_mirror.Upload();
			_mirror.CompleteUploads();

			LightGpuMirror.ForgetFrameGuardsForTests();
			_mirror.Upload();
			_mirror.CompleteUploads();
			Assert.AreEqual(1, MirrorCount());
			Assert.AreEqual(2f, RingX(0), Tolerance, "The remaining light at index 0.");
		}

		/// <summary>
		/// With three ring buffers (the default) the dynamic transforms go to another buffer each frame, so the GPU never
		/// waits for one it is still reading: three frames use three distinct buffers and the fourth is the first again,
		/// each holding that frame's positions. When the lights outgrow the ring it is replaced by a larger one, which
		/// must hold every light of that frame, and the rotation goes on.
		/// <para>Guards the ring writing into the buffer the GPU is reading (a stall, or lights at last frame's place),
		/// and growth dropping the lights added before it.</para>
		/// </summary>
		[Test]
		public void Ring_CyclesThroughItsBuffers_AndGrowthKeepsTheData()
		{
			var transforms = new List<Transform>();
			void AddLight()
			{
				var transform = Track(new GameObject()).transform;
				transforms.Add(transform);
				_store.AddSpotLight(transform, TestData.Spot(transforms.Count));
			}

			GraphicsBuffer Frame(float x)
			{
				foreach (var transform in transforms)
					transform.position = new Vector3(x, 0f, 0f);

				LightGpuMirror.ForgetFrameGuardsForTests();
				_mirror.Upload();
				_mirror.CompleteUploads();

				var buffer = _mirror.SpotLights.DynamicTransforms;
				var positions = Read<PackedTransformData>(buffer, transforms.Count);
				var wrong = 0;
				foreach (var position in positions)
					wrong += System.Math.Abs(position.Position.x - x) > Tolerance ? 1 : 0;

				Assert.AreEqual(0, wrong, $"Lights not at x = {x} in the frame's buffer ({transforms.Count} lights).");
				Assert.AreEqual(transforms.Count, _mirror.SpotLights.DynamicCount);
				return buffer;
			}

			AddLight();
			AddLight();

			var a = Frame(1f);
			var b = Frame(2f);
			var c = Frame(3f);
			Assert.AreNotSame(a, b);
			Assert.AreNotSame(b, c);
			Assert.AreNotSame(a, c);
			Assert.AreSame(a, Frame(4f), "The fourth frame writes the first buffer again.");
			Assert.AreSame(b, Frame(5f));

			// Past the ring's capacity: a new, larger ring with every light.
			var capacity = a.count;
			while (transforms.Count <= capacity)
				AddLight();

			var grown = Frame(6f);
			Assert.Greater(grown.count, capacity, "The ring grew.");
			Assert.GreaterOrEqual(grown.count, transforms.Count);

			var next = Frame(7f);
			var third = Frame(8f);
			Assert.AreNotSame(grown, next);
			Assert.AreNotSame(next, third);
			Assert.AreSame(grown, Frame(9f), "The new ring rotates like the old one.");
		}

		/// <summary>
		/// A mirror for the constant-buffer path keeps no structured buffers (the lights travel in per-camera records
		/// instead) but still owns the per-frame work on the store: its counts follow the store, and after its upload the
		/// store's dynamic lights and boxes are at their Transforms, which is where the record gather reads them. Alone,
		/// and next to a structured mirror of the same store (two features with different buffer types), where the
		/// structured one does the sync and both must see the moved lights.
		/// <para>Guards dynamic lights frozen at their spawn points on the constant-buffer path (OpenGL ES 3, WebGL 2),
		/// alone or beside a structured renderer.</para>
		/// </summary>
		[Test]
		public void ConstantBufferMirror_SyncsDynamicLightsAndBoxes_AloneOrBesideAStructuredOne([Values(false, true)] bool withStructuredSibling)
		{
			var store = Track(ScriptableObject.CreateInstance<LightStore>());
			var mirrors = LightGpuMirror.MirrorCount;
			var constant = LightGpuMirror.Acquire(store, 4, 4, constantBuffers: true);
			var structured = withStructuredSibling ? LightGpuMirror.Acquire(store, 4, 4) : null;

			try
			{
				Assert.IsTrue(constant.ConstantBuffers);
				Assert.AreEqual(mirrors + (withStructuredSibling ? 2 : 1), LightGpuMirror.MirrorCount, "One mirror per store and buffer type.");
				Assert.AreNotSame(constant, structured);
				Assert.AreSame(constant, LightGpuMirror.Acquire(store, 4, 4, constantBuffers: true), "The same type shares the mirror.");
				constant.Release();

				Assert.IsNull(constant.SpotLights.StaticTransforms, "No structured buffers on the constant-buffer path.");
				Assert.IsNull(constant.SpotLights.DynamicTransforms);
				Assert.IsNull(constant.PointLights.StaticLights);
				Assert.IsNull(constant.ClipBoxes.Buffer);

				var spot = Track(new GameObject()).transform;
				var point = Track(new GameObject()).transform;
				var box = Track(new GameObject()).transform;
				store.AddSpotLight(spot, TestData.Spot(1f));
				store.AddSpotLight(TestData.StaticAt(0f), TestData.Spot(1f));
				store.AddPointLight(point, Point(1f));
				var boxHandle = store.AddClipBox(box, new ClipBoxData { Size = Vector3.one });

				void Frame(float x)
				{
					spot.position = new Vector3(x, 0f, 0f);
					point.position = new Vector3(x + 1f, 0f, 0f);
					box.position = new Vector3(x + 2f, 0f, 0f);

					LightGpuMirror.ForgetFrameGuardsForTests();
					constant.Upload();
					structured?.Upload();
					constant.CompleteUploads();
					structured?.CompleteUploads();

					Assert.AreEqual(1, constant.SpotLights.StaticCount);
					Assert.AreEqual(1, constant.SpotLights.DynamicCount);
					Assert.AreEqual(1, constant.PointLights.DynamicCount);
					Assert.IsTrue(constant.ClipBoxes.Active);

					Assert.AreEqual(x, store.GetSpotLightTransforms(LightTransformMode.Dynamic)[0].Position.x, Tolerance, "The store's dynamic spot light.");
					Assert.AreEqual(x + 1f, store.GetPointLightTransforms(LightTransformMode.Dynamic)[0].Position.x, Tolerance, "The store's dynamic point light.");
					Assert.IsTrue(store.GetClipBoxes()[boxHandle.Slot.Index].Contains(new Unity.Mathematics.float3(x + 2f, 0f, 0f)), "The store's dynamic box.");

					if (structured == null)
						return;

					Assert.AreEqual(x, Read<PackedTransformData>(structured.SpotLights.DynamicTransforms, 1)[0].Position.x, Tolerance, "The structured mirror's ring.");
					Assert.AreEqual(x + 1f, Read<PackedPointTransformData>(structured.PointLights.DynamicTransforms, 1)[0].Position.x, Tolerance);
				}

				Frame(5f);
				Frame(9f);

				// The other order within a frame.
				if (structured != null)
				{
					spot.position = new Vector3(20f, 0f, 0f);
					LightGpuMirror.ForgetFrameGuardsForTests();
					structured.Upload();
					constant.Upload();
					structured.CompleteUploads();
					constant.CompleteUploads();
					Assert.AreEqual(20f, store.GetSpotLightTransforms(LightTransformMode.Dynamic)[0].Position.x, Tolerance);
				}
			}
			finally
			{
				constant.CompleteUploads();
				structured?.CompleteUploads();
				constant.Release();
				structured?.Release();
				store.Clear();
			}

			Assert.AreEqual(mirrors, LightGpuMirror.MirrorCount);
		}

		/// <summary>
		/// The feature's inspector shows what its buffer-size settings cost ("GPU 7.00 KB (allocates 64)") from two
		/// numbers per setting: bytes per item and the count actually allocated. Both are constants written next to the
		/// allocating code, not measured. Here they are measured: the mirror's real buffers (count times stride, over the
		/// capacity) must add up to the constants, per ring buffer too, and the count the attribute announces for a
		/// setting must be the buffers' capacity, for the spot, point and clip box settings.
		/// <para>Guards the readout drifting from reality when a buffer is added, resized or its growth rule changes
		/// (the point section and the clip box ring were added after the readout was written).</para>
		/// </summary>
		[Test]
		public void GpuBytesPerLight_AndTheInspectorReadout_MatchTheBuffersTheMirrorCreates([Values(1, 64, 65, 300)] int setting)
		{
			static Saesentsessis.Fuluma.Core.ByteSizeAttribute Readout(string field)
			{
				var info = typeof(Saesentsessis.Fuluma.Rendering.URP.FulumaRenderFeature).GetField(field,
					System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
				Assert.IsNotNull(info, $"FulumaRenderFeature.{field} is gone.");
				var attribute = (Saesentsessis.Fuluma.Core.ByteSizeAttribute)System.Attribute.GetCustomAttribute(info, typeof(Saesentsessis.Fuluma.Core.ByteSizeAttribute));
				Assert.IsNotNull(attribute, $"FulumaRenderFeature.{field} has no [ByteSize].");
				return attribute;
			}

			static long Bytes(GraphicsBuffer buffer) => (long)buffer.count * buffer.stride;

			const int ringLength = 2;
			var store = Track(ScriptableObject.CreateInstance<LightStore>());
			var mirror = LightGpuMirror.Acquire(store, setting, setting, ringLength, initialPointCapacity: setting);

			try
			{
				// Spot lights.
				var spot = mirror.SpotLights;
				var spotReadout = Readout("spotLightBufferSize");
				var capacity = spot.StaticLights.count;
				Assert.AreEqual(spotReadout.AllocatedCount(setting), capacity, "Spot lights: the count the inspector announces.");
				Assert.AreEqual((long)SpotLightGpuSection.GpuBytesPerLight * capacity,
					Bytes(spot.StaticTransforms) + Bytes(spot.StaticLights) + Bytes(spot.DynamicLights) + Bytes(spot.StaticClipBoxReferences)
					+ Bytes(spot.DynamicClipBoxReferences), "Spot lights: bytes outside the ring.");
				Assert.AreEqual((long)SpotLightGpuSection.GpuBytesPerLightPerRingBuffer * capacity, Bytes(spot.DynamicTransforms),
					"Spot lights: bytes of one ring buffer.");
				Assert.AreEqual(SpotLightGpuSection.GpuBytesPerLight, spotReadout.GpuBytesPerItem);
				Assert.AreEqual(SpotLightGpuSection.GpuBytesPerLightPerRingBuffer, spotReadout.GpuBytesPerItemPerBuffer);

				// Point lights.
				var point = mirror.PointLights;
				var pointReadout = Readout("pointLightBufferSize");
				capacity = point.StaticLights.count;
				Assert.AreEqual(pointReadout.AllocatedCount(setting), capacity, "Point lights: the count the inspector announces.");
				Assert.AreEqual((long)PointLightGpuSection.GpuBytesPerLight * capacity,
					Bytes(point.StaticTransforms) + Bytes(point.StaticLights) + Bytes(point.DynamicLights) + Bytes(point.StaticClipBoxReferences)
					+ Bytes(point.DynamicClipBoxReferences), "Point lights: bytes outside the ring.");
				Assert.AreEqual((long)PointLightGpuSection.GpuBytesPerLightPerRingBuffer * capacity, Bytes(point.DynamicTransforms),
					"Point lights: bytes of one ring buffer.");
				Assert.AreEqual(PointLightGpuSection.GpuBytesPerLight, pointReadout.GpuBytesPerItem);
				Assert.AreEqual(PointLightGpuSection.GpuBytesPerLightPerRingBuffer, pointReadout.GpuBytesPerItemPerBuffer);

				// Clip boxes: the changed-range buffer, and one ring buffer once a box follows a Transform.
				var boxReadout = Readout("clipBoxBufferSize");
				var boxCapacity = mirror.ClipBoxes.Buffer.count;
				Assert.AreEqual(boxReadout.AllocatedCount(setting), boxCapacity, "Clip boxes: the count the inspector announces.");
				Assert.AreEqual((long)ClipBoxGpuSection.GpuBytesPerClipBox * boxCapacity, Bytes(mirror.ClipBoxes.Buffer), "Clip boxes: bytes outside the ring.");
				Assert.AreEqual(ClipBoxGpuSection.GpuBytesPerClipBox, boxReadout.GpuBytesPerItem);
				Assert.AreEqual(ClipBoxGpuSection.GpuBytesPerClipBoxPerRingBuffer, boxReadout.GpuBytesPerItemPerBuffer);

				store.AddClipBox(Track(new GameObject()).transform, new ClipBoxData { Size = Vector3.one });
				mirror.Upload();
				mirror.CompleteUploads();
				Assert.IsTrue(mirror.ClipBoxes.FromRing);
				Assert.AreEqual((long)ClipBoxGpuSection.GpuBytesPerClipBoxPerRingBuffer * boxCapacity, Bytes(mirror.ClipBoxes.Buffer),
					"Clip boxes: bytes of one ring buffer.");

				// The setting the three sizes share for their rings.
				Assert.AreEqual("dynamicBufferCount", spotReadout.BufferCountField);
				Assert.AreEqual("dynamicBufferCount", pointReadout.BufferCountField);
				Assert.AreEqual("dynamicBufferCount", boxReadout.BufferCountField);
			}
			finally
			{
				mirror.CompleteUploads();
				mirror.Release();
				store.Clear();
			}
		}

		/// <summary>
		/// A second user of a store gets the mirror the first one made, whatever sizes it asks for (the feature's spot and
		/// point passes both acquire it); a store destroyed under its mirror leaves the mirror reporting an empty scene
		/// instead of throwing every frame; and a clip box ring grows past its first capacity with every box in it.
		/// <para>Guards two mirrors uploading one store (each consuming the other's dirty ranges), exceptions every
		/// frame after a store asset is deleted while a renderer still draws it, and dynamic boxes beyond the first 16
		/// missing on the GPU.</para>
		/// </summary>
		[Test]
		public void Mirror_SharedWhateverTheSizes_SurvivesADestroyedStore_AndGrowsItsBoxRing()
		{
			// Shared whatever the sizes.
			var count = LightGpuMirror.MirrorCount;
			var again = LightGpuMirror.Acquire(_store, 4096, 4096, ringLength: 1, initialPointCapacity: 4096);
			Assert.AreSame(_mirror, again);
			Assert.AreEqual(count, LightGpuMirror.MirrorCount);
			Assert.Less(_mirror.SpotLights.StaticLights.count, 4096, "The first user's sizes stay.");
			again.Release();

			// A box ring past its first capacity.
			var boxes = new List<(ClipBoxHandle handle, Transform transform)>();
			for (var i = 0; i < 3 * ClipBoxGpuSection.MinimumCapacity; i++)
			{
				var transform = Track(new GameObject()).transform;
				boxes.Add((_store.AddClipBox(transform, new ClipBoxData { Size = Vector3.one }), transform));
			}

			_mirror.Upload();
			_mirror.CompleteUploads();
			for (var i = 0; i < boxes.Count; i++)
				boxes[i].transform.position = new Vector3(10f * i, 0f, 0f);

			LightGpuMirror.ForgetFrameGuardsForTests();
			_mirror.Upload();
			_mirror.CompleteUploads();
			Assert.IsTrue(_mirror.ClipBoxes.FromRing);
			Assert.GreaterOrEqual(_mirror.ClipBoxes.Buffer.count, boxes.Count);

			var gpu = Read<PackedClipBoxData>(_mirror.ClipBoxes.Buffer, _store.ClipBoxIndexCount);
			var wrong = 0;
			for (var i = 0; i < boxes.Count; i++)
				wrong += gpu[boxes[i].handle.Slot.Index].Contains(new Unity.Mathematics.float3(10f * i, 0f, 0f)) ? 0 : 1;

			Assert.AreEqual(0, wrong, "Dynamic boxes that aren't at their Transform on the GPU after the ring grew.");

			// The store destroyed under the mirror.
			_store.AddSpotLight(TestData.StaticAt(0f), TestData.Spot(1f));
			_mirror.Upload();
			_mirror.CompleteUploads();
			Assert.AreEqual(1, _mirror.SpotLights.StaticCount);

			Object.DestroyImmediate(_store);
			LightGpuMirror.ForgetFrameGuardsForTests();
			_mirror.Upload();
			_mirror.CompleteUploads();
			Assert.AreEqual(0, _mirror.SpotLights.StaticCount + _mirror.SpotLights.DynamicCount, "A destroyed store draws nothing.");
			Assert.AreEqual(0, _mirror.PointLights.StaticCount + _mirror.PointLights.DynamicCount);
			Assert.IsFalse(_mirror.ClipBoxes.Active);

			_mirror.Release();
			_mirror = null;
			Assert.AreEqual(count - 1, LightGpuMirror.MirrorCount, "The mirror of a destroyed store can still be released.");
		}

		// ---------- Clears ----------

		/// <summary>
		/// The clears keep the store's memory and epoch and reset its dirty ranges, so the mirror does no full upload
		/// after them: whatever is added next has to mark itself. After <c>ClearSpotLights</c>, <c>ClearPointLights</c>,
		/// <c>ClearClipBoxes</c> and <c>Clear</c>, each followed by fewer or other lights and boxes (a new box landing on a
		/// non-zero index with holes below it), every GPU buffer must hold the new contents over the new counts, the
		/// lights' box references must point at the new boxes' indices, and the mirror must report nothing where the store
		/// is empty.
		/// <para>Guards a scene that is emptied and refilled at runtime (a level change reusing the store) drawing the
		/// previous lights' data, or new lights clipped by the previous boxes.</para>
		/// </summary>
		[Test]
		public void Upload_AfterClear_ThenRefill_ShowsOnlyTheNewData()
		{
			var liveBoxes = new List<int>();

			Transform NewTransform(float x)
			{
				var transform = Track(new GameObject()).transform;
				transform.position = new Vector3(x, 0f, 0f);
				return transform;
			}

			void UploadAndCheck(string when)
			{
				LightGpuMirror.ForgetFrameGuardsForTests();
				_mirror.Upload();
				_mirror.CompleteUploads();
				AssertGpuMatchesStore(when, liveBoxes);

				// The frame ends here: the clears below are immediate, as between frames (within the frame that uploaded,
				// they would wait for the next one, and the refilled lights' dense order would differ from the checks').
				LightGpuMirror.ForgetFrameGuardsForTests();
			}

			// The first scene: lights of every kind, boxes with references, some boxes removed again so the box allocator's
			// free order is shuffled.
			var boxes = new List<ClipBoxHandle>();
			for (var i = 0; i < 6; i++)
				boxes.Add(_store.AddClipBox(new Placement { Position = new Vector3(i * 10f, 0f, 0f), Rotation = Quaternion.identity }, new ClipBoxData { Size = Vector3.one }));

			for (var i = 0; i < 6; i++)
			{
				var spot = _store.AddSpotLight(TestData.StaticAt(i), TestData.Spot(i + 1f));
				_store.SetClipBoxes(spot, new[] { ClipBoxReference.Keep(boxes[i]) });
				var point = _store.AddPointLight(new Unity.Mathematics.float3(i, 1f, 0f), Point(i + 1f));
				_store.SetClipBoxes(point, new[] { ClipBoxReference.Subtract(boxes[5 - i]) });
			}

			for (var i = 0; i < 3; i++)
			{
				_store.AddSpotLight(NewTransform(20f + i), TestData.Spot(20f + i));
				_store.AddPointLight(NewTransform(30f + i), Point(30f + i));
			}

			Assert.IsTrue(_store.Remove(boxes[1]));
			Assert.IsTrue(_store.Remove(boxes[3]));
			Assert.IsTrue(_store.Remove(boxes[0]));
			liveBoxes.AddRange(new[] { boxes[2].Slot.Index, boxes[4].Slot.Index, boxes[5].Slot.Index });
			UploadAndCheck("the first scene");

			// Spot lights cleared and refilled with fewer.
			_store.ClearSpotLights();
			var newSpot = _store.AddSpotLight(TestData.StaticAt(100f), TestData.Spot(50f));
			_store.AddSpotLight(TestData.StaticAt(101f), TestData.Spot(51f));
			_store.AddSpotLight(NewTransform(102f), TestData.Spot(52f));
			UploadAndCheck("after ClearSpotLights and three new spot lights");
			Assert.AreEqual(2, _mirror.SpotLights.StaticCount);
			Assert.AreEqual(1, _mirror.SpotLights.DynamicCount);
			Assert.AreEqual(50f, Read<PackedSpotLightData>(_mirror.SpotLights.StaticLights, 1)[0].Range, Tolerance);
			Assert.AreEqual(100f, Read<PackedTransformData>(_mirror.SpotLights.StaticTransforms, 1)[0].Position.x, Tolerance);
			Assert.AreEqual(PackedClipBoxReferences.Empty, Read<PackedClipBoxReferences>(_mirror.SpotLights.StaticClipBoxReferences, 1)[0],
				"The new light at index 0 must not inherit the cleared light's box.");
			Assert.AreEqual(102f, Read<PackedTransformData>(_mirror.SpotLights.DynamicTransforms, 1)[0].Position.x, Tolerance);

			// Point lights cleared and refilled with fewer.
			_store.ClearPointLights();
			var newPoint = _store.AddPointLight(new Unity.Mathematics.float3(200f, 0f, 0f), Point(60f));
			_store.AddPointLight(NewTransform(201f), Point(61f));
			UploadAndCheck("after ClearPointLights and two new point lights");
			Assert.AreEqual(1, _mirror.PointLights.StaticCount);
			Assert.AreEqual(1, _mirror.PointLights.DynamicCount);
			Assert.AreEqual(60f, Read<PackedPointTransformData>(_mirror.PointLights.StaticTransforms, 1)[0].Range, Tolerance);
			Assert.AreEqual(PackedClipBoxReferences.Empty, Read<PackedClipBoxReferences>(_mirror.PointLights.StaticClipBoxReferences, 1)[0]);
			Assert.AreEqual(201f, Read<PackedPointTransformData>(_mirror.PointLights.DynamicTransforms, 1)[0].Position.x, Tolerance);

			// Boxes cleared: nothing active; then one new box, which doesn't land on index 0.
			_store.ClearClipBoxes();
			liveBoxes.Clear();
			UploadAndCheck("after ClearClipBoxes");
			Assert.IsFalse(_mirror.ClipBoxes.Active, "No boxes after the clear.");

			var room = _store.AddClipBox(new Placement { Position = new Vector3(500f, 0f, 0f), Rotation = Quaternion.identity }, new ClipBoxData { Size = Vector3.one });
			Assert.AreNotEqual(0, room.Slot.Index, "The setup should make the first box after the clear skip indices.");
			liveBoxes.Add(room.Slot.Index);
			Assert.IsTrue(_store.SetClipBoxes(newSpot, new[] { ClipBoxReference.Keep(room) }));
			Assert.IsTrue(_store.SetClipBoxes(newPoint, new[] { ClipBoxReference.Subtract(room) }));
			UploadAndCheck("after a new box on a non-zero index");
			Assert.IsTrue(_mirror.ClipBoxes.Active);

			var gpuRoom = Read<PackedClipBoxData>(_mirror.ClipBoxes.Buffer, room.Slot.Index + 1)[room.Slot.Index];
			Assert.IsTrue(gpuRoom.Contains(new Unity.Mathematics.float3(500f, 0f, 0f)), "The box on the GPU is the new one.");
			Assert.AreEqual(PackedClipBoxReferences.Encode(room.Slot.Index, ClipBoxRole.Keep),
				Read<PackedClipBoxReferences>(_mirror.SpotLights.StaticClipBoxReferences, 1)[0][0], "The spot light's reference on the GPU.");
			Assert.AreEqual(PackedClipBoxReferences.Encode(room.Slot.Index, ClipBoxRole.Subtract),
				Read<PackedClipBoxReferences>(_mirror.PointLights.StaticClipBoxReferences, 1)[0][0], "The point light's reference on the GPU.");

			// A dynamic box after the clear switches the boxes to the ring, with every box in it.
			var follower = _store.AddClipBox(NewTransform(600f), new ClipBoxData { Size = Vector3.one });
			liveBoxes.Add(follower.Slot.Index);
			UploadAndCheck("after a dynamic box");
			Assert.IsTrue(_mirror.ClipBoxes.FromRing);

			// Everything cleared: the mirror reports an empty scene; then a last refill.
			_store.Clear();
			liveBoxes.Clear();
			UploadAndCheck("after Clear");
			Assert.AreEqual(0, _mirror.SpotLights.StaticCount + _mirror.SpotLights.DynamicCount + _mirror.PointLights.StaticCount + _mirror.PointLights.DynamicCount);
			Assert.IsFalse(_mirror.ClipBoxes.Active);
			Assert.IsFalse(_mirror.ClipBoxes.FromRing, "No dynamic boxes are left.");

			_store.AddSpotLight(TestData.StaticAt(900f), TestData.Spot(90f));
			_store.AddPointLight(NewTransform(901f), Point(91f));
			UploadAndCheck("after Clear and a refill");
			Assert.AreEqual(900f, Read<PackedTransformData>(_mirror.SpotLights.StaticTransforms, 1)[0].Position.x, Tolerance);
			Assert.AreEqual(90f, Read<PackedSpotLightData>(_mirror.SpotLights.StaticLights, 1)[0].Range, Tolerance);
			Assert.AreEqual(901f, Read<PackedPointTransformData>(_mirror.PointLights.DynamicTransforms, 1)[0].Position.x, Tolerance);
			Assert.AreEqual(91f, Read<PackedPointTransformData>(_mirror.PointLights.DynamicTransforms, 1)[0].Range, Tolerance);

			// The store goes first: its TransformAccessArrays hold the Transforms above.
			_mirror.CompleteUploads();
			_store.Clear();
		}

		// ---------- Random mutations ----------

		/// <summary>
		/// The mirror uploads only what the store marked as changed (one dirty range per buffer, consumed by the upload),
		/// grows its buffers, moves the dynamic transforms through a ring and switches the clip boxes between changed-range
		/// uploads and a ring. A seeded random sequence of store calls (<see cref="LightStoreFuzzer"/>) runs with an upload
		/// after every one to three of them; after each upload every GPU buffer is read back and must equal the store's
		/// array over the lights it holds: static transforms and lights, dynamic lights, the current ring buffer, both
		/// clip box reference buffers (spot and point), and every live clip box. Guards a change that never reaches the
		/// GPU: a missed dirty mark after a swap-back removal, a clear, a growth or a batch draws stale data with no
		/// error anywhere. The existing upload tests cover one set, one growth and one release.
		/// <para>Indices without a live box are not compared: after <c>ClearClipBoxes</c> the store's array can have
		/// holes it never uploads (nothing references them); how many of those differ is logged.</para>
		/// </summary>
		[TestCase(3)]
		[TestCase(20261203)]
		public void Upload_AfterRandomMutations_GpuBuffersEqualTheStore(int seed)
		{
			const int steps = 1200;
			var fuzzer = new LightStoreFuzzer(_store, seed, MirrorMix);
			var uploadChoice = new System.Random(seed + 1);
			var liveBoxes = new List<int>();
			var uploads = 0;
			var staleHoles = 0;
			var largestCounts = (staticSpotLights: 0, boxes: 0);
			var clears = 0;

			try
			{
				for (var step = 0; step < steps; step++)
				{
					var operation = fuzzer.Step();
					if (operation is LightStoreFuzzer.Operation.ClearSpotLights or LightStoreFuzzer.Operation.ClearPointLights
					    or LightStoreFuzzer.Operation.ClearBoxes or LightStoreFuzzer.Operation.ClearEverything)
						clears++;

					// Two times out of three: let the changes pile up into one dirty range.
					if (uploadChoice.Next(3) != 0 && step != steps - 1)
						continue;

					// Each upload is a frame as far as the dynamic transforms are concerned (the test runner stays in one
					// Time.frameCount).
					LightGpuMirror.ForgetFrameGuardsForTests();
					_mirror.Upload();
					_mirror.CompleteUploads();
					uploads++;

					// The upload synced the dynamic lights and boxes with their Transforms.
					fuzzer.NoteEverythingSynced();
					fuzzer.Verify();

					largestCounts = (System.Math.Max(largestCounts.staticSpotLights, _store.StaticSpotLightCount),
						System.Math.Max(largestCounts.boxes, _store.ClipBoxIndexCount));

					fuzzer.GetLiveBoxIndices(liveBoxes);
					staleHoles += AssertGpuMatchesStore(fuzzer.Context, liveBoxes);
				}

				TestContext.WriteLine($"MIRROR FUZZ seed {seed}: {uploads} uploads checked over {steps} store calls; up to " +
				                      $"{largestCounts.staticSpotLights} static spot lights and {largestCounts.boxes} box indices at an upload; " +
				                      $"{clears} clears; {staleHoles} dead box indices differed from the store (not compared)");
				Assert.Greater(clears, 0, "The run should clear lights or boxes at least once.");
				Assert.Greater(largestCounts.staticSpotLights, LightGpuMirror.MinimumCapacity,
					"The run should grow a light pool past the mirror's first capacity.");
				Assert.Greater(largestCounts.boxes, ClipBoxGpuSection.MinimumCapacity,
					"The run should grow the clip boxes past the mirror's first capacity.");
			}
			finally
			{
				// The store goes first: its TransformAccessArrays hold the fuzzer's Transforms.
				_mirror.CompleteUploads();
				_store.Clear();
				fuzzer.Dispose();
			}
		}

		/// <summary>
		/// Reads every buffer of the mirror back and compares it with the store's arrays.
		/// </summary>
		/// <returns>How many indices without a live box hold something else on the GPU than in the store.</returns>
		private int AssertGpuMatchesStore(string context, List<int> liveBoxes)
		{
			if (_store.IsAllocated == false)
			{
				Assert.AreEqual(0, _mirror.SpotLights.StaticCount + _mirror.SpotLights.DynamicCount, $"{context}: spot lights of an empty store.");
				Assert.AreEqual(0, _mirror.PointLights.StaticCount + _mirror.PointLights.DynamicCount, $"{context}: point lights of an empty store.");
				return 0;
			}

			const LightTransformMode Static = LightTransformMode.Static;
			const LightTransformMode Dynamic = LightTransformMode.Dynamic;

			var spot = _mirror.SpotLights;
			Assert.AreEqual(_store.StaticSpotLightCount, spot.StaticCount, $"{context}: static spot light count.");
			Assert.AreEqual(_store.DynamicSpotLightCount, spot.DynamicCount, $"{context}: dynamic spot light count.");
			AssertSameBytes(_store.GetSpotLightTransforms(Static), spot.StaticTransforms, $"{context}: static spot transforms");
			AssertSameBytes(_store.GetSpotLights(Static), spot.StaticLights, $"{context}: static spot lights");
			AssertSameBytes(_store.GetSpotLightClipBoxReferences(Static), spot.StaticClipBoxReferences, $"{context}: static spot box references");
			AssertSameBytes(_store.GetSpotLightTransforms(Dynamic), spot.DynamicTransforms, $"{context}: dynamic spot transforms (ring)");
			AssertSameBytes(_store.GetSpotLights(Dynamic), spot.DynamicLights, $"{context}: dynamic spot lights");
			AssertSameBytes(_store.GetSpotLightClipBoxReferences(Dynamic), spot.DynamicClipBoxReferences, $"{context}: dynamic spot box references");

			var point = _mirror.PointLights;
			Assert.AreEqual(_store.StaticPointLightCount, point.StaticCount, $"{context}: static point light count.");
			Assert.AreEqual(_store.DynamicPointLightCount, point.DynamicCount, $"{context}: dynamic point light count.");
			AssertSameBytes(_store.GetPointLightTransforms(Static), point.StaticTransforms, $"{context}: static point transforms");
			AssertSameBytes(_store.GetPointLights(Static), point.StaticLights, $"{context}: static point lights");
			AssertSameBytes(_store.GetPointLightClipBoxReferences(Static), point.StaticClipBoxReferences, $"{context}: static point box references");
			AssertSameBytes(_store.GetPointLightTransforms(Dynamic), point.DynamicTransforms, $"{context}: dynamic point transforms (ring)");
			AssertSameBytes(_store.GetPointLights(Dynamic), point.DynamicLights, $"{context}: dynamic point lights");
			AssertSameBytes(_store.GetPointLightClipBoxReferences(Dynamic), point.DynamicClipBoxReferences, $"{context}: dynamic point box references");

			Assert.AreEqual(_store.ClipBoxCount > 0, _mirror.ClipBoxes.Active, $"{context}: clip boxes active.");
			Assert.AreEqual(_store.HasDynamicClipBoxes, _mirror.ClipBoxes.FromRing, $"{context}: clip boxes come from the ring.");

			var indexCount = _store.ClipBoxIndexCount;
			if (indexCount == 0)
				return 0;

			var buffer = _mirror.ClipBoxes.Buffer;
			Assert.GreaterOrEqual(buffer.count, indexCount, $"{context}: clip box buffer capacity.");
			var gpuBoxes = Read<PackedClipBoxData>(buffer, indexCount);
			var storeBoxes = _store.GetClipBoxes();
			var differing = 0;

			for (var index = 0; index < indexCount; index++)
			{
				var same = gpuBoxes[index].Row0.Equals(storeBoxes[index].Row0) && gpuBoxes[index].Row1.Equals(storeBoxes[index].Row1)
				           && gpuBoxes[index].Row2.Equals(storeBoxes[index].Row2);
				if (same)
					continue;

				Assert.IsFalse(liveBoxes.Contains(index), $"{context}: clip box {index} on the GPU isn't the store's " +
				                                          $"(GPU row 0 {gpuBoxes[index].Row0}, store {storeBoxes[index].Row0}).");
				differing++;
			}

			return differing;
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}
