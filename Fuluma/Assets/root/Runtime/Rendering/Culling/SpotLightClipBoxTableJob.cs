using Saesentsessis.Fuluma.Data;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Constant-buffer path: builds the camera's clip box table from the boxes its gathered clip lights reference, in draw
	/// order, and rewrites their references to table indices. A light whose boxes don't all fit the table is skipped: its
	/// range becomes 0 (the proxy collapses to a point and draws nothing), so no light ever glows without its boxes.
	/// </summary>
	[BurstCompile(FloatMode = FloatMode.Fast, CompileSynchronously = true)]
	internal struct SpotLightClipBoxTableJob : IJob
	{
		public const int SkippedLightsStat = 0;
		public const int UsedBoxesStat = 1;
		public const int NeededBoxesStat = 2;

		private const uint NoReference = PackedClipBoxReferences.None;
		private const uint IndexMask = PackedClipBoxReferences.IndexMask;
		private const uint SubtractBit = PackedClipBoxReferences.SubtractBit;

		/// <summary>
		/// Two unused slots in one 32-bit word.
		/// </summary>
		private const uint NoReferences = NoReference | (NoReference << 16);

		/// <summary>
		/// Per slot: compact start, kept count, first record row, plain lights (see <see cref="SpotLightRecordGatherJob"/>).
		/// </summary>
		[ReadOnly] public NativeArray<int4> Slots;

		/// <summary>
		/// The store's packed boxes as rows, by box index (<see cref="SpotLightRecords.BoxRows"/> per box).
		/// </summary>
		[ReadOnly] public NativeArray<uint4> StoreBoxes;

		/// <summary>
		/// Boxes the table holds, the empty box in row 0 included (at least 1).
		/// </summary>
		public int Capacity;

		public NativeArray<uint4> Records;

		/// <summary>
		/// Scratch, one entry per store box index: its table index, or -1.
		/// </summary>
		public NativeArray<int> Remap;

		public NativeArray<uint4> Table;

		/// <summary>
		/// Skipped lights, boxes in the table (the empty box included), distinct boxes the gathered lights reference.
		/// </summary>
		public NativeArray<int> Stats;

		/// <summary>
		/// Both 16-bit references of <paramref name="pair"/> rewritten to table indices (Subtract bit kept).
		/// </summary>
		private uint Remap16(uint pair, int storeBoxCount, ref int used, ref int needed, ref bool fits)
		{
			var low = RemapOne(pair & 0xFFFFu, storeBoxCount, ref used, ref needed, ref fits);
			var high = RemapOne(pair >> 16, storeBoxCount, ref used, ref needed, ref fits);
			return low | (high << 16);
		}

		private uint RemapOne(uint reference, int storeBoxCount, ref int used, ref int needed, ref bool fits)
		{
			if (reference == NoReference)
				return NoReference;

			var box = (int)(reference & IndexMask);
			if (box >= storeBoxCount)
				return NoReference;

			var tableIndex = Remap[box];
			if (tableIndex == -1)
			{
				needed++;
				if (used >= Capacity)
				{
					// Counted once: later lights referencing it also miss it.
					Remap[box] = -2;
					fits = false;
					return NoReference;
				}

				tableIndex = used++;
				Remap[box] = tableIndex;
				for (var r = 0; r < SpotLightRecords.BoxRows; r++)
					Table[tableIndex * SpotLightRecords.BoxRows + r] = StoreBoxes[box * SpotLightRecords.BoxRows + r];
			}
			else if (tableIndex == -2)
			{
				fits = false;
				return NoReference;
			}

			return (uint)tableIndex | (reference & SubtractBit);
		}

		public void Execute()
		{
			for (var box = 0; box < Remap.Length; box++)
				Remap[box] = -1;

			// Table box 0 is the empty box (zeros), like the store's reserved box: unused slots (None, 0) point at it, so a
			// shader reading an unused slot's box stays inside the table.
			for (var r = 0; r < SpotLightRecords.BoxRows; r++)
				Table[r] = uint4.zero;

			var used = 1;
			var needed = 0;
			var skipped = 0;
			var storeBoxCount = StoreBoxes.Length / SpotLightRecords.BoxRows;

			for (var slot = 0; slot < Slots.Length; slot++)
			{
				var layout = Slots[slot];
				for (var local = layout.w; local < layout.y; local++)
				{
					var row = layout.z + SpotLightRecords.RowInSlot(local, layout.w);
					var references = Records[row + 2].xy;
					var fits = true;

					references.x = Remap16(references.x, storeBoxCount, ref used, ref needed, ref fits);
					references.y = Remap16(references.y, storeBoxCount, ref used, ref needed, ref fits);

					if (fits)
					{
						Records[row + 2] = new uint4(references, 0u, 0u);
						continue;
					}

					// Range 0 (the float's bits are 0 too): the proxy collapses onto the light's position and draws nothing.
					var data = Records[row + 1];
					data.y = 0u;
					Records[row + 1] = data;
					Records[row + 2] = new uint4(NoReferences, NoReferences, 0u, 0u);
					skipped++;
				}
			}

			Stats[SkippedLightsStat] = skipped;
			Stats[UsedBoxesStat] = used;
			Stats[NeededBoxesStat] = needed;
		}
	}
}
