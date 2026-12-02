using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Jobs;

namespace Saesentsessis.Fuluma.Rendering.Buffers
{
	/// <summary>
	/// The spot lights of a <see cref="LightGpuMirror"/> (<see cref="LightGpuMirror.SpotLights"/>).
	/// </summary>
	internal sealed class SpotLightGpuSection : LightGpuSection<PackedTransformData, PackedSpotLightData>
	{
		/// <summary>
		/// GPU memory per light of capacity outside the ring: static transforms, light data and clip box references, dynamic
		/// light data and clip box references.
		/// </summary>
		internal const int GpuBytesPerLight =
			PackedTransformData.Size + PackedSpotLightData.Size + PackedClipBoxReferences.Size // static pool
			+ PackedSpotLightData.Size + PackedClipBoxReferences.Size; // dynamic pool

		/// <summary>
		/// GPU memory per light of capacity in each buffer of the ring: a dynamic transform.
		/// </summary>
		internal const int GpuBytesPerLightPerRingBuffer = PackedTransformData.Size;

		public SpotLightGpuSection(int capacity, int ringLength) : base(capacity, ringLength)
		{
		}

		protected override int GetCount(LightStore store, LightTransformMode mode)
			=> store.GetSpotLights(mode).Length; // dense: lights pending removal stay drawn until the next frame

		protected override NativeArray<PackedTransformData> GetTransforms(LightStore store, LightTransformMode mode)
			=> store.GetSpotLightTransforms(mode);

		protected override NativeArray<PackedSpotLightData> GetLights(LightStore store, LightTransformMode mode)
			=> store.GetSpotLights(mode);

		protected override void ConsumeDirtyRanges(LightStore store, LightTransformMode mode, out BufferRange transforms,
			out BufferRange lights)
			=> store.ConsumeSpotLightDirtyRanges(mode, out transforms, out lights);

		protected override NativeArray<PackedClipBoxReferences> GetClipBoxReferences(LightStore store, LightTransformMode mode)
			=> store.GetSpotLightClipBoxReferences(mode);

		protected override BufferRange ConsumeClipBoxDirtyRange(LightStore store, LightTransformMode mode)
			=> store.ConsumeSpotLightClipBoxDirtyRange(mode);

		protected override unsafe JobHandle ScheduleDynamicCopy(LightStore store, void* destination)
			=> store.ScheduleDynamicSpotLightCopy(destination);

		protected override JobHandle ScheduleDynamicSync(LightStore store) => store.ScheduleDynamicSpotLightSync();
	}
}
