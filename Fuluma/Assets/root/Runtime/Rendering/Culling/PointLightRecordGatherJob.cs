using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Constant-buffer path: copies every kept visible point light's packed transform, light data and clip box references
	/// into its record rows (<see cref="PointLightRecords"/>), batch by batch over the compact draw layout. Rows are raw bits
	/// (<c>uint4</c>): colors, halves and references would be NaNs as floats.
	/// </summary>
	[BurstCompile(FloatMode = FloatMode.Fast, CompileSynchronously = true)]
	internal struct PointLightRecordGatherJob : IJobParallelForBatch
	{
		public const int BatchSize = 256;

		/// <summary>
		/// Visible light indices in the compact draw layout.
		/// </summary>
		[ReadOnly] public NativeArray<uint> Indices;

		/// <summary>
		/// Per slot: compact start and kept count (x, y).
		/// </summary>
		[ReadOnly] public NativeArray<int2> Slots;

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

				var index = (int)Indices[i];
				var dynamic = slot >= SlotsPerPool;
				var references = dynamic ? DynamicReferences : StaticReferences;
				var packed = index < references.Length ? references[index] : new uint2(uint.MaxValue, uint.MaxValue);
				var light = dynamic ? DynamicLights[index] : StaticLights[index];

				var row = PointLightRecords.Row(i);
				Records[row] = dynamic ? DynamicTransforms[index] : StaticTransforms[index];
				Records[row + 1] = light;
				Records[row + PointLightRecords.ReferencesRow] = new uint4(packed, 0u, 0u);
			}
		}
	}
}
