using Saesentsessis.Fuluma.Data;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Constant-buffer path: builds the camera's clip box table from the boxes its gathered point lights reference, in draw
	/// order, and rewrites their references (xy of each record's references row, <see cref="PointLightRecords"/>) to
	/// table indices. A light whose boxes don't all fit the table is skipped: its range becomes 0 (the proxy collapses to a
	/// point and draws nothing), so no light ever glows without its boxes.
	/// </summary>
	[BurstCompile(FloatMode = FloatMode.Fast, CompileSynchronously = true)]
	internal struct PointLightClipBoxTableJob : IJob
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
		/// Records gathered for the camera's visible lights.
		/// </summary>
		public int LightCount;

		/// <summary>
		/// The store's packed boxes as rows, by box index (<see cref="PointLightRecords.BoxRows"/> per box).
		/// </summary>
		[ReadOnly] public NativeArray<uint4> StoreBoxes;

		/// <summary>
		/// Boxes the table holds, the empty box in row 0 included (at least 1).
		/// </summary>
		public int Capacity;

		public NativeArray<uint4> Records;

		/// <summary>
		/// Scratch, one entry per store box index: its table index, -1 (not in the table yet) or -2 (didn't fit).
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
				for (var r = 0; r < PointLightRecords.BoxRows; r++)
					Table[tableIndex * PointLightRecords.BoxRows + r] = StoreBoxes[box * PointLightRecords.BoxRows + r];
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
			for (var r = 0; r < PointLightRecords.BoxRows; r++)
				Table[r] = uint4.zero;

			var used = 1;
			var needed = 0;
			var skipped = 0;
			var storeBoxCount = StoreBoxes.Length / PointLightRecords.BoxRows;

			for (var light = 0; light < LightCount; light++)
			{
				var row = PointLightRecords.Row(light);
				// The references are the data row's zw; its xy (the light data) stay as they are.
				var data = Records[row + PointLightRecords.DataRow];
				if (data.z == NoReferences && data.w == NoReferences)
					continue;

				var fits = true;
				data.z = Remap16(data.z, storeBoxCount, ref used, ref needed, ref fits);
				data.w = Remap16(data.w, storeBoxCount, ref used, ref needed, ref fits);

				if (fits)
				{
					Records[row + PointLightRecords.DataRow] = data;
					continue;
				}

				// Range 0 (the float's bits are 0 too): the proxy collapses onto the light's position and draws nothing.
				var transform = Records[row];
				transform.w = 0u;
				Records[row] = transform;
				data = Records[row + PointLightRecords.DataRow];
				Records[row + PointLightRecords.DataRow] = new uint4(data.xy, NoReferences, NoReferences);
				skipped++;
			}

			Stats[SkippedLightsStat] = skipped;
			Stats[UsedBoxesStat] = used;
			Stats[NeededBoxesStat] = needed;
		}
	}
}
