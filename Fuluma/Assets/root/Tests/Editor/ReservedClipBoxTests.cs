using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Clip box index 0 is the store's reserved empty box (all zeros) and an unused reference slot is 0, so a shader that
	/// reads the box of an unused slot reads zeros inside the buffer. Every copy of the boxes must keep it: the store's
	/// array, the GPU buffer, each ring buffer and the constant-buffer box tables.
	/// <para>Guards the Metal GPU page fault of 0.4.2: FXC flattened the branch that skipped unused slots, so the general
	/// clip class (three boxes) read box 0x7FFF, far past the buffer; Direct3D returns zeros there, Metal faults.</para>
	/// </summary>
	public class ReservedClipBoxTests
	{
		private readonly List<Object> _created = new();
		private LightStore _store;

		private static Placement PlacementAt(float3 position) => new() { Position = position, Rotation = Quaternion.identity };

		private static T[] Read<T>(GraphicsBuffer buffer, int count) where T : struct
		{
			var result = new T[count];
			buffer.GetData(result, 0, 0, count);
			return result;
		}

		private static void AssertEmptyBox(PackedClipBoxData box, string where)
			=> Assert.AreEqual(default(PackedClipBoxData), box, $"{where}: the reserved empty box isn't all zeros.");

		[SetUp]
		public void SetUp() => _store = Track(ScriptableObject.CreateInstance<LightStore>());

		[TearDown]
		public void TearDown()
		{
			for (var i = _created.Count - 1; i >= 0; i--)
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);

			_created.Clear();
		}

		// ---------- References ----------

		[Test]
		public void References_UnusedSlotIsZero_AndPointsAtTheEmptyBox()
		{
			Assert.AreEqual(0, PackedClipBoxReferences.None);
			Assert.AreEqual(PackedClipBoxReferences.EmptyBoxIndex, PackedClipBoxReferences.None & PackedClipBoxReferences.IndexMask,
				"An unused slot's box index must be the reserved empty box.");
			Assert.AreEqual(default(PackedClipBoxReferences), PackedClipBoxReferences.Empty, "No references is all zeros.");
			Assert.AreEqual(0, default(PackedClipBoxReferences).UsedCount);
			Assert.Throws<System.ArgumentOutOfRangeException>(
				() => PackedClipBoxReferences.Encode(PackedClipBoxReferences.EmptyBoxIndex, ClipBoxRole.Subtract));
		}

		/// <summary>
		/// The shaders' constants for the references are the C# ones: the shaders test a slot against
		/// <c>FULUMA_CLIP_BOX_NONE</c> and load the box at <c>reference &amp; FULUMA_CLIP_BOX_INDEX_MASK</c>.
		/// </summary>
		[Test]
		public void References_ShaderConstantsMatch()
		{
			var shaderPath = AssetDatabase.GetAssetPath(Shader.Find("Hidden/Fuluma/Analytical/SpotLight"));
			Assert.IsNotEmpty(shaderPath, "The spot light shader's asset.");
			var library = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(shaderPath), "..", "ShaderLibrary", "ClipBoxes.hlsl"));
			var source = File.ReadAllText(library);

			Assert.AreEqual((int)PackedClipBoxReferences.None, Define(source, "FULUMA_CLIP_BOX_NONE"));
			Assert.AreEqual((int)PackedClipBoxReferences.IndexMask, Define(source, "FULUMA_CLIP_BOX_INDEX_MASK"));
			Assert.AreEqual((int)PackedClipBoxReferences.SubtractBit, Define(source, "FULUMA_CLIP_BOX_SUBTRACT"));
		}

		private static int Define(string source, string name)
		{
			var match = Regex.Match(source, $@"#define\s+{name}\s+(0x[0-9A-Fa-f]+|\d+)u?\b");
			Assert.IsTrue(match.Success, $"{name} isn't defined in ClipBoxes.hlsl.");
			var value = match.Groups[1].Value;
			return value.StartsWith("0x") ? System.Convert.ToInt32(value.Substring(2), 16) : int.Parse(value);
		}

		// ---------- Store ----------

		/// <summary>
		/// Through adds (past the first capacity), removals, holes reused, shape and placement edits, dynamic boxes and
		/// their sync, and clears, index 0 stays the empty box, no box gets it, and the count leaves it out.
		/// </summary>
		[Test]
		public void Store_EmptyBox_SurvivesEveryOperation()
		{
			var light = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			AssertStore(0, "after allocation");
			Assert.AreEqual(1, _store.ClipBoxIndexCount, "The empty box's index is in use from the start.");

			var boxes = new List<ClipBoxHandle>();
			var transforms = new List<Transform>();
			for (var i = 0; i < 40; i++)
			{
				ClipBoxHandle handle;
				if (i % 4 == 3)
				{
					var transform = Track(new GameObject()).transform;
					transform.position = new Vector3(i, 0f, 0f);
					transforms.Add(transform);
					handle = _store.AddClipBox(transform, ClipBoxData.Default);
				}
				else
				{
					handle = _store.AddClipBox(PlacementAt(new float3(i, 0f, 0f)), ClipBoxData.Default);
				}

				AssertNotReserved(handle);
				boxes.Add(handle);
			}

			AssertStore(40, "after 40 adds");

			Assert.IsTrue(_store.SetClipBoxes(light, new[] { ClipBoxReference.Keep(boxes[1]), ClipBoxReference.Subtract(boxes[3]),
				ClipBoxReference.Keep(boxes[5]) }));
			for (var i = 0; i < 10; i++)
				Assert.IsTrue(_store.Remove(boxes[i * 3]));

			AssertStore(30, "after 10 removals");

			for (var i = 0; i < 10; i++)
				AssertNotReserved(_store.AddClipBox(PlacementAt(new float3(100f + i, 0f, 0f)), ClipBoxData.Default));

			AssertStore(40, "after the holes are reused");

			Assert.IsTrue(_store.SetClipBoxShape(boxes[1], new ClipBoxData { Size = new Vector3(3f, 3f, 3f) }));
			Assert.IsTrue(_store.SetClipBoxPlacement(boxes[2], PlacementAt(new float3(0f, 9f, 0f))));
			foreach (var transform in transforms)
				transform.position += Vector3.up;

			_store.ScheduleDynamicClipBoxSync().Complete();
			AssertStore(40, "after edits and the dynamic sync");

			_store.ClearClipBoxes();
			AssertStore(0, "after ClearClipBoxes");
			Assert.AreEqual(1, _store.ClipBoxIndexCount, "Only the empty box's index after a clear.");
			AssertNotReserved(_store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default));

			_store.Clear();
			AssertStore(0, "after Clear");
			AssertNotReserved(_store.AddClipBox(Track(new GameObject()).transform, ClipBoxData.Default));
			AssertStore(1, "after an add following Clear");
		}

		/// <summary>
		/// A default handle points at index 0 with version 0: it never names the empty box, so nothing can remove, edit or
		/// reference it.
		/// </summary>
		[Test]
		public void Store_DefaultHandle_NeverReachesTheEmptyBox()
		{
			var light = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			_store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);

			var none = default(ClipBoxHandle);
			Assert.IsFalse(_store.Contains(none));
			Assert.IsFalse(_store.Remove(none));
			Assert.IsFalse(_store.SetClipBoxShape(none, ClipBoxData.Default));
			Assert.IsFalse(_store.SetClipBoxPlacement(none, PlacementAt(float3.zero)));
			Assert.IsFalse(_store.SetClipBoxes(light, new[] { ClipBoxReference.Keep(none) }));
			AssertStore(1, "after the default handle's calls");
		}

		private void AssertStore(int count, string step)
		{
			Assert.AreEqual(count, _store.ClipBoxCount, $"{step}: box count.");
			var boxes = _store.GetClipBoxes();
			Assert.IsTrue(boxes.IsCreated && boxes.Length > PackedClipBoxReferences.EmptyBoxIndex, $"{step}: no empty box.");
			AssertEmptyBox(boxes[PackedClipBoxReferences.EmptyBoxIndex], step);
		}

		private static void AssertNotReserved(in ClipBoxHandle handle)
			=> Assert.AreNotEqual(PackedClipBoxReferences.EmptyBoxIndex, handle.Slot.Index, "A box got the reserved index.");

		// ---------- GPU buffers ----------

		/// <summary>
		/// The mirror's box buffer holds the empty box at 0: after the first upload, after growing past its first capacity
		/// (a new buffer), and after a clear.
		/// </summary>
		[Test]
		public void Mirror_StaticBuffer_HoldsTheEmptyBox()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();
			var mirror = LightGpuMirror.Acquire(_store, 4, 4);
			try
			{
				_store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
				mirror.Upload();
				mirror.CompleteUploads();
				AssertEmptyBox(Read<PackedClipBoxData>(mirror.ClipBoxes.Buffer, 1)[0], "first upload");

				var first = mirror.ClipBoxes.Buffer;
				for (var i = 0; i < 40; i++)
					_store.AddClipBox(PlacementAt(new float3(i, 0f, 0f)), ClipBoxData.Default);

				LightGpuMirror.ForgetFrameGuardsForTests();
				mirror.Upload();
				mirror.CompleteUploads();
				Assert.AreNotSame(first, mirror.ClipBoxes.Buffer, "The buffer grew (the test needs a new one).");
				AssertEmptyBox(Read<PackedClipBoxData>(mirror.ClipBoxes.Buffer, 1)[0], "after growing");

				_store.ClearClipBoxes();
				_store.AddClipBox(PlacementAt(new float3(5f, 0f, 0f)), ClipBoxData.Default);
				LightGpuMirror.ForgetFrameGuardsForTests();
				mirror.Upload();
				mirror.CompleteUploads();
				AssertEmptyBox(Read<PackedClipBoxData>(mirror.ClipBoxes.Buffer, 1)[0], "after a clear");
			}
			finally
			{
				mirror.Release();
			}
		}

		/// <summary>
		/// With dynamic boxes every frame writes the next buffer of the ring: each of them holds the empty box at 0.
		/// </summary>
		[Test]
		public void Mirror_EveryRingBuffer_HoldsTheEmptyBox()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();
			const int ringLength = 3;
			var mirror = LightGpuMirror.Acquire(_store, 4, 4, ringLength: ringLength);
			try
			{
				_store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
				_store.AddClipBox(Track(new GameObject()).transform, ClipBoxData.Default);

				var seen = new List<GraphicsBuffer>();
				for (var frame = 0; frame < ringLength + 1; frame++)
				{
					LightGpuMirror.ForgetFrameGuardsForTests();
					mirror.Upload();
					mirror.CompleteUploads();
					Assert.IsTrue(mirror.ClipBoxes.FromRing, "Dynamic boxes upload through the ring.");

					var buffer = mirror.ClipBoxes.Buffer;
					if (seen.Contains(buffer) == false)
						seen.Add(buffer);

					AssertEmptyBox(Read<PackedClipBoxData>(buffer, 1)[0], $"ring frame {frame}");
				}

				Assert.AreEqual(ringLength, seen.Count, "Every ring buffer was written and read.");
			}
			finally
			{
				mirror.Release();
			}
		}

		// ---------- Constant-buffer box tables ----------

		/// <summary>
		/// The point light table job keeps table box 0 the empty box (whatever the table held before), maps unused slots to
		/// it, puts real boxes from 1 on, and a light whose boxes don't fit keeps no references.
		/// </summary>
		[Test]
		public void PointTable_ReservesTheEmptyBox()
		{
			const int boxRows = PointLightRecords.BoxRows;
			using var storeBoxes = StoreBoxes(4, boxRows);
			using var records = new NativeArray<uint4>(3 * PointLightRecords.Rows, Allocator.TempJob);
			using var table = Garbage(3 * boxRows);
			using var remap = new NativeArray<int>(4, Allocator.TempJob);
			using var stats = new NativeArray<int>(3, Allocator.TempJob);

			var clipped = References((2, ClipBoxRole.Keep), (3, ClipBoxRole.Subtract));
			var overflow = References((1, ClipBoxRole.Keep), (2, ClipBoxRole.Keep), (3, ClipBoxRole.Subtract));
			Write(records, PointLightRecords.Row(0) + PointLightRecords.DataRow, new uint4(7u, 8u, clipped));
			Write(records, PointLightRecords.Row(1) + PointLightRecords.DataRow, new uint4(7u, 8u, 0u, 0u));
			Write(records, PointLightRecords.Row(2) + PointLightRecords.DataRow, new uint4(7u, 8u, overflow));
			Write(records, PointLightRecords.Row(2), new uint4(1u, 2u, 3u, math.asuint(5f)));

			new PointLightClipBoxTableJob
			{
				LightCount = 3,
				StoreBoxes = storeBoxes,
				Capacity = 3,
				Records = records,
				Remap = remap,
				Table = table,
				Stats = stats
			}.Run();

			AssertTable(table, storeBoxes, boxRows, records[PointLightRecords.Row(0) + PointLightRecords.DataRow].zw);
			Assert.AreEqual(new uint2(0u, 0u), records[PointLightRecords.Row(1) + PointLightRecords.DataRow].zw, "No boxes stay none.");
			Assert.AreEqual(new uint2(0u, 0u), records[PointLightRecords.Row(2) + PointLightRecords.DataRow].zw, "A skipped light keeps no references.");
			Assert.AreEqual(0u, records[PointLightRecords.Row(2)].w, "A skipped light's range is 0.");
			Assert.AreEqual(1, stats[PointLightClipBoxTableJob.SkippedLightsStat]);
			Assert.AreEqual(3, stats[PointLightClipBoxTableJob.UsedBoxesStat], "The empty box and two real ones.");
		}

		/// <summary>
		/// The spot light table job, like <see cref="PointTable_ReservesTheEmptyBox"/>.
		/// </summary>
		[Test]
		public void SpotTable_ReservesTheEmptyBox()
		{
			const int boxRows = SpotLightRecords.BoxRows;
			using var storeBoxes = StoreBoxes(4, boxRows);
			using var records = new NativeArray<uint4>(3 * SpotLightRecords.ClipRows, Allocator.TempJob);
			using var slots = new NativeArray<int4>(1, Allocator.TempJob);
			using var table = Garbage(3 * boxRows);
			using var remap = new NativeArray<int>(4, Allocator.TempJob);
			using var stats = new NativeArray<int>(3, Allocator.TempJob);

			// One slot of three clip lights (no plain ones): compact start, kept count, first record row, plain count.
			Write(slots, 0, new int4(0, 3, 0, 0));
			var row0 = SpotLightRecords.RowInSlot(0, 0);
			var row1 = SpotLightRecords.RowInSlot(1, 0);
			var row2 = SpotLightRecords.RowInSlot(2, 0);
			Write(records, row0 + 2, new uint4(References((2, ClipBoxRole.Keep), (3, ClipBoxRole.Subtract)), 0u, 0u));
			Write(records, row1 + 2, new uint4(0u, 0u, 0u, 0u));
			Write(records, row2 + 2, new uint4(References((1, ClipBoxRole.Keep), (2, ClipBoxRole.Keep), (3, ClipBoxRole.Subtract)), 0u, 0u));
			Write(records, row2 + 1, new uint4(1u, math.asuint(5f), 3u, 4u));

			new SpotLightClipBoxTableJob
			{
				Slots = slots,
				StoreBoxes = storeBoxes,
				Capacity = 3,
				Records = records,
				Remap = remap,
				Table = table,
				Stats = stats
			}.Run();

			AssertTable(table, storeBoxes, boxRows, records[row0 + 2].xy);
			Assert.AreEqual(new uint2(0u, 0u), records[row1 + 2].xy, "No boxes stay none.");
			Assert.AreEqual(new uint2(0u, 0u), records[row2 + 2].xy, "A skipped light keeps no references.");
			Assert.AreEqual(0u, records[row2 + 1].y, "A skipped light's range is 0.");
			Assert.AreEqual(1, stats[SpotLightClipBoxTableJob.SkippedLightsStat]);
			Assert.AreEqual(3, stats[SpotLightClipBoxTableJob.UsedBoxesStat], "The empty box and two real ones.");
		}

		/// <summary>
		/// Box <c>b</c> of the store is every row filled with <c>b + 1</c>, box 0 the empty box.
		/// </summary>
		private static NativeArray<uint4> StoreBoxes(int count, int boxRows)
		{
			var boxes = new NativeArray<uint4>(count * boxRows, Allocator.TempJob);
			for (var b = 1; b < count; b++)
			for (var r = 0; r < boxRows; r++)
				boxes[b * boxRows + r] = new uint4((uint)b + 1u);

			return boxes;
		}

		private static NativeArray<uint4> Garbage(int rows)
		{
			var table = new NativeArray<uint4>(rows, Allocator.TempJob);
			for (var r = 0; r < rows; r++)
				table[r] = new uint4(0xDEADBEEFu);

			return table;
		}

		private static uint2 References(params (int box, ClipBoxRole role)[] boxes)
		{
			var references = PackedClipBoxReferences.Empty;
			for (var i = 0; i < boxes.Length; i++)
				references[i] = PackedClipBoxReferences.Encode(boxes[i].box, boxes[i].role);

			return new uint2(references.Slots01, references.Slots23);
		}

		/// <summary>
		/// Table box 0 is zeros; the clipped light (store boxes 2 keep, 3 subtract) points at table boxes 1 and 2 holding
		/// those boxes, its unused slots at 0.
		/// </summary>
		private static void AssertTable(NativeArray<uint4> table, NativeArray<uint4> storeBoxes, int boxRows, uint2 remapped)
		{
			for (var r = 0; r < boxRows; r++)
				Assert.AreEqual(uint4.zero, table[r], $"Table box 0 (the empty box), row {r}.");

			var references = new PackedClipBoxReferences { Slots01 = remapped.x, Slots23 = remapped.y };
			Assert.IsTrue(PackedClipBoxReferences.TryDecode(references[0], out var keep, out var keepRole));
			Assert.IsTrue(PackedClipBoxReferences.TryDecode(references[1], out var subtract, out var subtractRole));
			Assert.AreEqual((1, ClipBoxRole.Keep), (keep, keepRole));
			Assert.AreEqual((2, ClipBoxRole.Subtract), (subtract, subtractRole));
			Assert.AreEqual(PackedClipBoxReferences.None, references[2]);
			Assert.AreEqual(PackedClipBoxReferences.None, references[3]);

			for (var r = 0; r < boxRows; r++)
			{
				Assert.AreEqual(storeBoxes[2 * boxRows + r], table[1 * boxRows + r], $"Table box 1 is store box 2, row {r}.");
				Assert.AreEqual(storeBoxes[3 * boxRows + r], table[2 * boxRows + r], $"Table box 2 is store box 3, row {r}.");
			}
		}

		/// <summary>
		/// Writes an element of an array declared with <c>using var</c> (whose elements can't be assigned directly).
		/// </summary>
		private static void Write<T>(NativeArray<T> array, int index, T value) where T : struct => array[index] = value;

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}
