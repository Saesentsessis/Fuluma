using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Constant-buffer path: copies every kept visible light's packed transform, light data and (for lights drawn with
	/// clip boxes) box references into its record rows (<see cref="SpotLightRecords"/>), batch by batch over the compact
	/// draw layout. Rows are raw bits (<c>uint4</c>): colors, halves and references would be NaNs as floats.
	/// </summary>
	[BurstCompile(FloatMode = FloatMode.Fast, CompileSynchronously = true)]
	internal struct SpotLightRecordGatherJob : IJobParallelForBatch
	{
		public const int BatchSize = 256;

		/// <summary>
		/// Visible light indices in the compact draw layout.
		/// </summary>
		[ReadOnly] public NativeArray<uint> Indices;

		/// <summary>
		/// Per slot: compact start, kept count, first record row, plain lights (drawn without clip boxes, first).
		/// </summary>
		[ReadOnly] public NativeArray<int4> Slots;

		/// <summary>
		/// Slots per pool: slots below it are static lights, the rest dynamic.
		/// </summary>
		public int SlotsPerPool;

		[ReadOnly] public NativeArray<uint4> StaticTransforms;
		[ReadOnly] public NativeArray<uint4> StaticLights;
		[ReadOnly] public NativeArray<uint2> StaticReferences;
		[ReadOnly] public NativeArray<uint4> DynamicTransforms;
		[ReadOnly] public NativeArray<uint4> DynamicLights;
		[ReadOnly] public NativeArray<uint2> DynamicReferences;

		[NativeDisableParallelForRestriction] public NativeArray<uint4> Records;

		public void Execute(int startIndex, int count)
		{
			var slot = 0;
			for (var i = startIndex; i < startIndex + count; i++)
			{
				while (i >= Slots[slot].x + Slots[slot].y)
					slot++;

				var layout = Slots[slot];
				var local = i - layout.x;
				var row = layout.z + SpotLightRecords.RowInSlot(local, layout.w);
				var index = (int)Indices[i];
				var dynamic = slot >= SlotsPerPool;

				Records[row] = dynamic ? DynamicTransforms[index] : StaticTransforms[index];
				Records[row + 1] = dynamic ? DynamicLights[index] : StaticLights[index];

				if (local < layout.w)
					continue;

				var references = dynamic ? DynamicReferences : StaticReferences;
				var packed = index < references.Length ? references[index] : default; // no references: None (0) in every slot
				Records[row + 2] = new uint4(packed, 0u, 0u);
			}
		}
	}
}
