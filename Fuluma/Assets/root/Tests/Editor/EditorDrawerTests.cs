using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Editor.Components;
using Saesentsessis.Fuluma.Editor.Core;
using Saesentsessis.Fuluma.Editor.Data;
using Saesentsessis.Fuluma.Editor.Drawing;
using Saesentsessis.Fuluma.Editor.Proxy;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Utils;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The logic behind four Inspector widgets, called directly (no GUI event needed): the LOD bar's Insert Before and
	/// Delete, the clip box slots' warnings, the spot light's inner/outer angle slider, and the memory readout under
	/// capacity fields. No graphics device needed.
	/// </summary>
	public class EditorDrawerTests
	{
		private static float[] ScreenSizes(SerializedObject serialized)
		{
			serialized.Update();
			var lods = serialized.FindProperty("lods");
			var sizes = new float[lods.arraySize];
			for (var i = 0; i < sizes.Length; i++)
				sizes[i] = lods.GetArrayElementAtIndex(i).FindPropertyRelative("screenSize").floatValue;

			return sizes;
		}

		private readonly List<Object> _created = new();

		[TearDown]
		public void TearDown()
		{
			for (var i = _created.Count - 1; i >= 0; i--)
			{
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);
			}

			_created.Clear();
		}

		// ---------- LOD bar commands ----------

		/// <summary>
		/// Right-clicking the LOD bar inserts a LOD before the clicked one or deletes it. Insert Before copies the clicked
		/// LOD (its mesh settings included) and gives the copy the upper half of the clicked LOD's range on the bar's
		/// square-root scale; Delete removes the LOD; neither goes past the asset's eight LODs or below one, and an index
		/// outside the list does nothing. For the spot asset (bands) and the point asset (mesh kind and resolution).
		/// <para>Guards an insert that lands on the wrong side or outside the clicked range (thresholds out of order,
		/// which the pass then rejects), a ninth LOD the culler has no bucket for, and a delete that empties the asset.</para>
		/// </summary>
		[Test]
		public void LodBarCommands_InsertInTheUpperHalfOfTheRange_AndDeleteKeepsOneLod([Values(false, true)] bool pointLights)
		{
			Object asset;
			if (pointLights)
			{
				var descriptor = Track(ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>());
				descriptor.SetLods(new[]
				{
					PointLightProxyDescriptor.Octahedron(0.36f, 3),
					PointLightProxyDescriptor.Banded(0.04f, LightQuality.Fast, 8, 6, 4),
					PointLightProxyDescriptor.Octahedron(0f, 0)
				});
				asset = descriptor;
			}
			else
			{
				var descriptor = Track(ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>());
				descriptor.SetLods(new[]
				{
					new SpotLightProxyDescriptor(0.36f, 16, 12, 9, 7, 4),
					new SpotLightProxyDescriptor(0.04f, LightQuality.Fast, 8, 4),
					new SpotLightProxyDescriptor(0f, 3)
				});
				asset = descriptor;
			}

			var editor = (ProxyArrayDescriptorEditor)Track(UnityEditor.Editor.CreateEditor(asset));
			var serialized = editor.serializedObject;

			void Apply(LodBarCommand command, int index)
			{
				var sizes = ScreenSizes(serialized);
				editor.ApplyCommand(command, index, sizes);
				serialized.ApplyModifiedPropertiesWithoutUndo();
			}

			int LodCount() => pointLights ? ((PointLightProxyArrayDescriptor)asset).LodCount : ((SpotLightProxyArrayDescriptor)asset).LodCount;

			// Before LOD 1 (range 36% to 4%: bar 0.4 to 0.8): the copy ends at bar 0.6 = 16%.
			Apply(LodBarCommand.InsertBefore, 1);
			var after = ScreenSizes(serialized);
			Assert.AreEqual(4, after.Length);
			Assert.AreEqual(0.36f, after[0], 1e-6f);
			Assert.AreEqual(0.16f, after[1], 1e-5f, "The new LOD takes the upper half of the range on the bar's scale.");
			Assert.AreEqual(0.04f, after[2], 1e-6f, "The clicked LOD keeps its threshold.");
			Assert.AreEqual(0f, after[3], 1e-6f);

			// The copy has the clicked LOD's mesh settings.
			if (pointLights)
			{
				var lods = ((PointLightProxyArrayDescriptor)asset).Lods;
				Assert.AreEqual(PointLightProxyMesh.Banded, lods[1].Mesh);
				Assert.AreEqual(LightQuality.Fast, lods[1].Quality);
				CollectionAssert.AreEqual(new[] { 8, 6, 4 }, lods[1].BandResolutions.ToArray());
				Assert.AreEqual(PointLightProxyMesh.Banded, lods[2].Mesh);
			}
			else
			{
				var lods = ((SpotLightProxyArrayDescriptor)asset).Lods;
				Assert.AreEqual(LightQuality.Fast, lods[1].Quality);
				CollectionAssert.AreEqual(lods[2].BandResolutions.ToArray(), lods[1].BandResolutions.ToArray());
			}

			// Before LOD 0 (100% to 36%: bar 0 to 0.4): bar 0.2 = 64%.
			Apply(LodBarCommand.InsertBefore, 0);
			after = ScreenSizes(serialized);
			Assert.AreEqual(5, after.Length);
			Assert.AreEqual(0.64f, after[0], 1e-5f);
			Assert.AreEqual(0.36f, after[1], 1e-6f);

			// Before the last LOD (4% to 0%: bar 0.8 to 1): bar 0.9 = 1%.
			Apply(LodBarCommand.InsertBefore, 4);
			after = ScreenSizes(serialized);
			Assert.AreEqual(6, after.Length);
			Assert.AreEqual(0.01f, after[4], 1e-5f);
			for (var i = 1; i < after.Length; i++)
				Assert.Less(after[i], after[i - 1], $"Thresholds stay in descending order (LOD {i}).");

			// Outside the list, and no command: nothing.
			Apply(LodBarCommand.InsertBefore, 6);
			Apply(LodBarCommand.Delete, -1);
			Apply(LodBarCommand.None, 2);
			Assert.AreEqual(6, LodCount());

			// Up to eight, never nine.
			Apply(LodBarCommand.InsertBefore, 0);
			Apply(LodBarCommand.InsertBefore, 0);
			Assert.AreEqual(8, LodCount());
			Apply(LodBarCommand.InsertBefore, 0);
			Apply(LodBarCommand.InsertBefore, 7);
			Assert.AreEqual(8, LodCount(), "Never more LODs than the culler has buckets for.");

			// Delete down to one, never none.
			var first = ScreenSizes(serialized);
			Apply(LodBarCommand.Delete, 2);
			after = ScreenSizes(serialized);
			Assert.AreEqual(7, after.Length);
			Assert.AreEqual(first[1], after[1]);
			Assert.AreEqual(first[3], after[2], "Deleting LOD 2 moves the later LODs up.");

			for (var i = 0; i < 10; i++)
				Apply(LodBarCommand.Delete, 0);

			Assert.AreEqual(1, LodCount(), "The last LOD can't be deleted.");
			LogAssert.NoUnexpectedReceived();
		}

		// ---------- Clip box slot warnings ----------

		/// <summary>
		/// Under each clip box slot the Inspector says why its box has no effect, one reason per slot, the most important
		/// first: a box of another store (it can never apply), a disabled box, a box an earlier slot already names (with
		/// that slot's index). An empty slot and a working box say nothing.
		/// <para>Guards a silent slot for a box that does nothing (the user looks for the bug in the scene), and the
		/// wrong reason shown when two apply.</para>
		/// </summary>
		[Test]
		public void ClipBoxSlotIssues_NameTheMostImportantReason_PerSlot()
		{
			var store = Track(ScriptableObject.CreateInstance<LightStore>());
			var otherStore = Track(ScriptableObject.CreateInstance<LightStore>());

			FakeLightClipBox Box(string name, LightStore boxStore, bool active)
			{
				var go = Track(new GameObject(name));
				go.SetActive(false);
				var box = go.AddComponent<FakeLightClipBox>();
				box.OverrideStore = boxStore;
				go.SetActive(active);
				return box;
			}

			var working = Box("Working", store, true);
			var disabled = Box("Disabled", store, false);
			var foreign = Box("Foreign", otherStore, true);
			var foreignDisabled = Box("Foreign Disabled", otherStore, false);
			var defaultStore = Box("Default Store", null, false);

			var lightObject = Track(new GameObject("Light"));
			lightObject.SetActive(false);
			var light = lightObject.AddComponent<FakeSpotLight>();
			light.OverrideStore = store;

			void Expect(ClipBoxSlots slots, int index, ClipBoxSlotsDrawer.SlotIssue issue, int expectedFirstUse, string what)
			{
				var actual = ClipBoxSlotsDrawer.IssueOf(light, slots, index, out var firstUse);
				Assert.AreEqual(issue, actual, what);
				Assert.AreEqual(expectedFirstUse, firstUse, what + " (first use)");
			}

			var slots = new ClipBoxSlots(new ClipBoxSlot(working, ClipBoxRole.Keep), default, new ClipBoxSlot(disabled, ClipBoxRole.Subtract),
				new ClipBoxSlot(working, ClipBoxRole.Subtract));
			Expect(slots, 0, ClipBoxSlotsDrawer.SlotIssue.None, -1, "A working box.");
			Expect(slots, 1, ClipBoxSlotsDrawer.SlotIssue.None, -1, "An empty slot.");
			Expect(slots, 2, ClipBoxSlotsDrawer.SlotIssue.Disabled, -1, "A disabled box.");
			Expect(slots, 3, ClipBoxSlotsDrawer.SlotIssue.Duplicate, 0, "A box slot 0 already names.");

			slots = new ClipBoxSlots(new ClipBoxSlot(foreign, ClipBoxRole.Keep), new ClipBoxSlot(foreignDisabled, ClipBoxRole.Keep),
				new ClipBoxSlot(foreign, ClipBoxRole.Keep), new ClipBoxSlot(defaultStore, ClipBoxRole.Keep));
			Expect(slots, 0, ClipBoxSlotsDrawer.SlotIssue.OtherStore, -1, "A box of another store.");
			Expect(slots, 1, ClipBoxSlotsDrawer.SlotIssue.OtherStore, -1, "Another store wins over disabled.");
			Expect(slots, 2, ClipBoxSlotsDrawer.SlotIssue.OtherStore, -1, "Another store wins over duplicate.");
			Expect(slots, 3, ClipBoxSlotsDrawer.SlotIssue.OtherStore, -1, "A box of the default store, for a light of an override store.");

			slots = new ClipBoxSlots(new ClipBoxSlot(disabled, ClipBoxRole.Keep), new ClipBoxSlot(disabled, ClipBoxRole.Keep),
				new ClipBoxSlot(working, ClipBoxRole.Keep), new ClipBoxSlot(working, ClipBoxRole.Keep));
			Expect(slots, 1, ClipBoxSlotsDrawer.SlotIssue.Disabled, -1, "Disabled wins over duplicate.");
			Expect(slots, 3, ClipBoxSlotsDrawer.SlotIssue.Duplicate, 2, "The duplicate names the earlier slot.");

			// Both on the default store: the same store.
			light.OverrideStore = null;
			slots = new ClipBoxSlots(new ClipBoxSlot(defaultStore, ClipBoxRole.Keep), new ClipBoxSlot(working, ClipBoxRole.Keep));
			Expect(slots, 0, ClipBoxSlotsDrawer.SlotIssue.Disabled, -1, "Light and box both use the default store: only disabled.");
			Expect(slots, 1, ClipBoxSlotsDrawer.SlotIssue.OtherStore, -1, "A box of an override store, for a light of the default store.");
		}

		// ---------- Spot light angles ----------

		/// <summary>
		/// The spot light Inspector edits the inner and outer angle with one two-ended slider and writes only the angle
		/// that was edited, so a multi-selection keeps each light's other angle. The one exception: an outer angle made
		/// smaller than the inner angle pulls the inner angle down with it (inner may never exceed outer), unless the
		/// selected lights have different inner angles and the inner end wasn't touched.
		/// <para>Guards an edit of one end overwriting the other end on every selected light, and an inner angle left
		/// above the outer one (the packed angle scale turns negative).</para>
		/// </summary>
		[Test]
		public void SpotLightAngles_WriteOnlyTheEditedEnd_AndAShrunkOuterAnglePullsTheInnerAlong()
		{
			FakeSpotLight Light(float inner, float outer)
			{
				var go = Track(new GameObject("Spot"));
				go.SetActive(false);
				var light = go.AddComponent<FakeSpotLight>();
				var data = SpotLightData.Default;
				data.InnerAngleDegrees = inner;
				data.OuterAngleDegrees = outer;
				light.Data = data;
				return light;
			}

			void Apply(SerializedObject serialized, float inner, float outer, bool innerChanged, bool outerChanged)
			{
				serialized.Update();
				var data = serialized.FindProperty("data");
				SpotLightDataDrawer.ApplyAngles(data.FindPropertyRelative(nameof(SpotLightData.InnerAngleDegrees)),
					data.FindPropertyRelative(nameof(SpotLightData.OuterAngleDegrees)), inner, outer, innerChanged, outerChanged);
				serialized.ApplyModifiedPropertiesWithoutUndo();
			}

			// One light.
			var single = Light(30f, 60f);
			var one = new SerializedObject(single);
			Apply(one, 99f, 99f, false, false);
			Assert.AreEqual((30f, 60f), (single.Data.InnerAngleDegrees, single.Data.OuterAngleDegrees), "Nothing edited: nothing written.");

			Apply(one, 20f, 99f, true, false);
			Assert.AreEqual((20f, 60f), (single.Data.InnerAngleDegrees, single.Data.OuterAngleDegrees), "Inner end only.");

			Apply(one, 99f, 80f, false, true);
			Assert.AreEqual((20f, 80f), (single.Data.InnerAngleDegrees, single.Data.OuterAngleDegrees), "Outer end only.");

			Apply(one, 20f, 12f, false, true);
			Assert.AreEqual((12f, 12f), (single.Data.InnerAngleDegrees, single.Data.OuterAngleDegrees), "A smaller outer angle pulls the inner along.");

			Apply(one, 50f, 40f, true, true);
			Assert.AreEqual((40f, 40f), (single.Data.InnerAngleDegrees, single.Data.OuterAngleDegrees), "Both ends: inner is capped by outer.");

			// Two lights with different angles, edited together.
			var a = Light(10f, 50f);
			var b = Light(40f, 90f);
			var both = new SerializedObject(new Object[] { a, b });

			Apply(both, 99f, 70f, false, true);
			Assert.AreEqual((10f, 70f), (a.Data.InnerAngleDegrees, a.Data.OuterAngleDegrees), "Outer end on two lights: each keeps its inner angle.");
			Assert.AreEqual((40f, 70f), (b.Data.InnerAngleDegrees, b.Data.OuterAngleDegrees));

			Apply(both, 25f, 99f, true, false);
			Assert.AreEqual((25f, 70f), (a.Data.InnerAngleDegrees, a.Data.OuterAngleDegrees), "Inner end on two lights.");
			Assert.AreEqual((25f, 70f), (b.Data.InnerAngleDegrees, b.Data.OuterAngleDegrees));

			// Same inner angle on both now: a smaller outer angle pulls it along on both.
			Apply(both, 25f, 15f, false, true);
			Assert.AreEqual((15f, 15f), (a.Data.InnerAngleDegrees, a.Data.OuterAngleDegrees));
			Assert.AreEqual((15f, 15f), (b.Data.InnerAngleDegrees, b.Data.OuterAngleDegrees));
		}

		// ---------- Memory readout ----------

		/// <summary>
		/// The grey line under a capacity field tells how much memory its value allocates: the count after the minimum
		/// and the power-of-two rounding, times the bytes per item, where the GPU part includes the per-buffer bytes times
		/// the sibling "Dynamic Buffer Count" field. For the feature's three buffer sizes with 1, 2 and 3 buffers the
		/// readout must match the constants next to the allocating code, mention the allocated count only when it differs
		/// from the field, and survive a missing sibling field and a negative value.
		/// <para>Guards a readout that forgets the ring buffers (the largest part for dynamic lights) or shows the typed
		/// value's size when the allocation is rounded up: the user sizes buffers by it.</para>
		/// </summary>
		[Test]
		public void ByteSizeReadout_CountsTheRingBuffers_AndTheRoundedAllocation()
		{
			// Nothing is applied to the feature: the readout reads the Inspector's pending values, and applying would
			// run the feature's OnValidate (which builds passes and clamps the count).
			var feature = Track(ScriptableObject.CreateInstance<FulumaRenderFeature>());
			var serialized = new SerializedObject(feature);

			var spotSize = new ByteSizeAttribute(0, SpotLightGpuSection.GpuBytesPerLight, LightGpuMirror.MinimumCapacity, true,
				SpotLightGpuSection.GpuBytesPerLightPerRingBuffer, "dynamicBufferCount");
			var pointSize = new ByteSizeAttribute(0, PointLightGpuSection.GpuBytesPerLight, LightGpuMirror.MinimumCapacity, true,
				PointLightGpuSection.GpuBytesPerLightPerRingBuffer, "dynamicBufferCount");
			var boxSize = new ByteSizeAttribute(0, ClipBoxGpuSection.GpuBytesPerClipBox, ClipBoxGpuSection.MinimumCapacity, true,
				ClipBoxGpuSection.GpuBytesPerClipBoxPerRingBuffer, "dynamicBufferCount");

			for (var buffers = 1; buffers <= 3; buffers++)
			{
				serialized.FindProperty("dynamicBufferCount").intValue = buffers;

				Assert.AreEqual(SpotLightGpuSection.GpuBytesPerLight + (long)buffers * SpotLightGpuSection.GpuBytesPerLightPerRingBuffer,
					ByteSizeDrawer.GpuBytesPerItem(spotSize, serialized.FindProperty("spotLightBufferSize")), $"Spot lights, {buffers} buffer(s).");
				Assert.AreEqual(PointLightGpuSection.GpuBytesPerLight + (long)buffers * PointLightGpuSection.GpuBytesPerLightPerRingBuffer,
					ByteSizeDrawer.GpuBytesPerItem(pointSize, serialized.FindProperty("pointLightBufferSize")), $"Point lights, {buffers} buffer(s).");
				Assert.AreEqual(ClipBoxGpuSection.GpuBytesPerClipBox + (long)buffers * ClipBoxGpuSection.GpuBytesPerClipBoxPerRingBuffer,
					ByteSizeDrawer.GpuBytesPerItem(boxSize, serialized.FindProperty("clipBoxBufferSize")), $"Clip boxes, {buffers} buffer(s).");
			}

			// A negative buffer count counts as none; a sibling that doesn't exist as one buffer; no sibling named: none.
			serialized.FindProperty("dynamicBufferCount").intValue = -5;
			var property = serialized.FindProperty("spotLightBufferSize");
			Assert.AreEqual((long)SpotLightGpuSection.GpuBytesPerLight, ByteSizeDrawer.GpuBytesPerItem(spotSize, property));
			var missingSibling = new ByteSizeAttribute(0, 100, 0, false, 10, "noSuchField");
			Assert.AreEqual(110L, ByteSizeDrawer.GpuBytesPerItem(missingSibling, property));
			Assert.AreEqual(100L, ByteSizeDrawer.GpuBytesPerItem(new ByteSizeAttribute(0, 100), property));
			serialized.Dispose();
			feature.Dispose();

			// The label: GPU only, rounded up to the minimum and to a power of two, the count shown when it differs.
			Assert.AreEqual($"GPU {FormatUtils.FormatByteSize(256L * 160)}", ByteSizeDrawer.SizeLabel(spotSize, 256, 160));
			Assert.AreEqual($"GPU {FormatUtils.FormatByteSize(512L * 160)} (allocates 512)", ByteSizeDrawer.SizeLabel(spotSize, 300, 160));
			Assert.AreEqual($"GPU {FormatUtils.FormatByteSize(64L * 160)} (allocates 64)", ByteSizeDrawer.SizeLabel(spotSize, 1, 160),
				"Below the minimum capacity.");
			Assert.AreEqual($"GPU {FormatUtils.FormatByteSize(64L * 160)} (allocates 64)", ByteSizeDrawer.SizeLabel(spotSize, -7, 160),
				"A negative field value.");

			// CPU and GPU together, CPU alone, neither.
			var cpuAndGpu = new ByteSizeAttribute(24, 16);
			Assert.AreEqual($"CPU {FormatUtils.FormatByteSize(2400)}, GPU {FormatUtils.FormatByteSize(1600)}", ByteSizeDrawer.SizeLabel(cpuAndGpu, 100, 16));
			Assert.AreEqual($"CPU {FormatUtils.FormatByteSize(2400)}", ByteSizeDrawer.SizeLabel(new ByteSizeAttribute(24, 0), 100, 0));
			Assert.AreEqual(string.Empty, ByteSizeDrawer.SizeLabel(new ByteSizeAttribute(0, 0), 100, 0));

			// A count whose bytes pass 2 GB doesn't overflow.
			var large = ByteSizeDrawer.SizeLabel(new ByteSizeAttribute(0, 4096), int.MaxValue, 4096);
			Assert.AreEqual($"GPU {FormatUtils.FormatByteSize((long)int.MaxValue * 4096)}", large);
			LogAssert.NoUnexpectedReceived();
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}
