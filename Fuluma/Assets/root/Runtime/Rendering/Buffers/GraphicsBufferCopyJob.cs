using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace Saesentsessis.Fuluma.Rendering.Buffers
{
	/// <summary>
	/// One block copy into a locked graphics buffer, off the main thread: the store's copies of synced dynamic lights and
	/// boxes into the region a <see cref="Saesentsessis.Rendering.Buffers.GraphicsBufferRing"/> locked for them.
	/// </summary>
	/// <remarks>
	/// <b>The destination is a region Unity handed out from <c>LockBufferForWrite</c>.</b> It stays valid until
	/// <c>UnlockBufferAfterWrite</c>, which is why the job's handle goes to the ring's <c>EndWrite</c>: the ring unlocks
	/// only after it completes. Getting that order wrong hands the driver a buffer that a worker thread is still filling.
	/// </remarks>
	[BurstCompile(DisableSafetyChecks = true, FloatMode = FloatMode.Fast)]
	internal unsafe struct GraphicsBufferCopyJob : IJob
	{
		[NativeDisableUnsafePtrRestriction] public void* SourcePtr;
		[NativeDisableUnsafePtrRestriction] public void* DestinationPtr;

		public long ByteCount;

		public void Execute()
		{
			UnsafeUtility.MemCpy(DestinationPtr, SourcePtr, ByteCount);
		}
	}
}