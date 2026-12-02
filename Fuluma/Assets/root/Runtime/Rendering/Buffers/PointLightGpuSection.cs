using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Jobs;

namespace Saesentsessis.Fuluma.Rendering.Buffers
{
	/// <summary>
	/// The point lights of a <see cref="LightGpuMirror"/> (<see cref="LightGpuMirror.PointLights"/>).
	/// </summary>
	internal sealed class PointLightGpuSection : LightGpuSection<PackedPointTransformData, PackedPointLightData>
	{
		/// <summary>
		/// GPU memory per light of capacity outside the ring: static transforms, light data and clip box references, dynamic
		/// light data and clip box references.
		/// </summary>
		internal const int GpuBytesPerLight =
			PackedPointTransformData.Size + PackedPointLightData.Size + PackedClipBoxReferences.Size // static pool
			+ PackedPointLightData.Size + PackedClipBoxReferences.Size; // dynamic pool

		/// <summary>
		/// GPU memory per light of capacity in each buffer of the ring: a dynamic transform (position and range).
		/// </summary>
		internal const int GpuBytesPerLightPerRingBuffer = PackedPointTransformData.Size;

		public PointLightGpuSection(int capacity, int ringLength) : base(capacity, ringLength)
		{
		}

		protected override int GetCount(LightStore store, LightTransformMode mode)
			=> store.GetPointLights(mode).Length; // dense: lights pending removal stay drawn until the next frame

		protected override NativeArray<PackedPointTransformData> GetTransforms(LightStore store, LightTransformMode mode)
			=> store.GetPointLightTransforms(mode);

		protected override NativeArray<PackedPointLightData> GetLights(LightStore store, LightTransformMode mode)
			=> store.GetPointLights(mode);

		protected override void ConsumeDirtyRanges(LightStore store, LightTransformMode mode, out BufferRange transforms,
			out BufferRange lights)
			=> store.ConsumePointLightDirtyRanges(mode, out transforms, out lights);

		protected override NativeArray<PackedClipBoxReferences> GetClipBoxReferences(LightStore store, LightTransformMode mode)
			=> store.GetPointLightClipBoxReferences(mode);

		protected override BufferRange ConsumeClipBoxDirtyRange(LightStore store, LightTransformMode mode)
			=> store.ConsumePointLightClipBoxDirtyRange(mode);

		protected override unsafe JobHandle ScheduleDynamicCopy(LightStore store, void* destination)
			=> store.ScheduleDynamicPointLightCopy(destination);

		protected override JobHandle ScheduleDynamicSync(LightStore store) => store.ScheduleDynamicPointLightSync();
	}
}
