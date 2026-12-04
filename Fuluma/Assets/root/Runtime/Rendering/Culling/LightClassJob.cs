using Saesentsessis.Fuluma.Data;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

// Scheduled from non-generic code with each concrete type; registered anyway, so Burst compiles them ahead of time
// whatever schedules them.
[assembly: RegisterGenericJobType(typeof(Saesentsessis.Fuluma.Rendering.Culling.LightClassJob<Saesentsessis.Fuluma.Data.PackedSpotLightData>))]
[assembly: RegisterGenericJobType(typeof(Saesentsessis.Fuluma.Rendering.Culling.LightClassJob<Saesentsessis.Fuluma.Data.PackedPointLightData>))]

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Orders every visible-light region of one light pool by class, so each class draws with its own variant: the clip
	/// class (<see cref="ClipClasses.Of"/>, with clip boxes) and a flag of the light's profile
	/// (<see cref="ProfileFlags"/>): for point lights whether it draws with a two-color gradient, for spot lights whether it
	/// is profiled (drawn through the lookup table). Lights without the flag then draw with the variant they always had,
	/// with nothing of the flagged path.
	/// </summary>
	/// <remarks>
	/// One job per bucket of the pool, after its culling job: a stable counting sort of the region's indices by
	/// <see cref="LightClasses.Key"/> (each key computed once into a byte per light, then every index copied to its
	/// class's range), the counts per class written to <see cref="ClassCounts"/>. Burst compiles one job per light type
	/// (<typeparamref name="TLight"/>). It replaced an in-place (American flag) sort that computed every key twice and
	/// swapped in scattered order: 65536 point lights, a third of them profiled, 15 ns per visible light on an
	/// i5-11400F.
	/// </remarks>
	// Performance-tuned on 2026-12-04 (docs/dev/CullingAssembly.md, "Class partition"). Remove this comment with any
	// change to the job: performance passes skip what carries it.
	[BurstCompile(FloatMode = FloatMode.Fast, CompileSynchronously = true)]
	internal unsafe struct LightClassJob<TLight> : IJobParallelFor where TLight : unmanaged, IProfiledLightData
	{
		/// <summary>
		/// The pool's clip box references, when ordering by clip class (else every light counts as without boxes).
		/// </summary>
		[ReadOnly] public NativeArray<PackedClipBoxReferences> References;

		/// <summary>
		/// The pool's lights (their profile index), when ordering by profile flag.
		/// </summary>
		[ReadOnly] public NativeArray<TLight> Lights;

		/// <summary>
		/// Per profile index its flag (0 to <see cref="LightClasses.FlagCount"/> - 1); indices past it are 0.
		/// </summary>
		[ReadOnly] public NativeArray<byte> ProfileFlags;

		public bool ByClipClass;
		public bool ByProfile;

		/// <summary>
		/// The clip class of every light when not ordering by clip class.
		/// </summary>
		public int DefaultClipClass;

		[NativeDisableParallelForRestriction, NativeDisableContainerSafetyRestriction]
		public NativeArray<uint> Indices;

		[ReadOnly, NativeDisableContainerSafetyRestriction]
		public NativeArray<int> Counters;

		[ReadOnly] public NativeArray<int> RegionStarts;

		[NativeDisableParallelForRestriction, NativeDisableContainerSafetyRestriction]
		public NativeArray<LightClassCounts> ClassCounts;

		public int SlotStart;

		public void Execute(int bucket)
		{
			var slot = SlotStart + bucket;
			var start = RegionStarts[slot];
			var count = Counters[slot];

			const int classCount = LightClasses.Count;
			var counts = stackalloc int[classCount];
			var next = stackalloc int[classCount];
			for (var key = 0; key < classCount; key++)
				counts[key] = 0;

			if (count > 0)
				Sort((uint*)Indices.GetUnsafePtr() + start, count, counts, next);

			var result = default(LightClassCounts);
			for (var key = 0; key < classCount; key++)
				result[key] = counts[key];

			ClassCounts[slot] = result;
		}

		/// <summary>
		/// Counts the classes of <paramref name="count"/> indices (keys kept as bytes), then copies every index to its class's
		/// range in the order they came.
		/// </summary>
		private void Sort(uint* indices, int count, int* counts, int* next)
		{
			var keys = (byte*)UnsafeUtility.Malloc(count, 1, Allocator.Temp);
			var original = (uint*)UnsafeUtility.Malloc(count * sizeof(uint), 4, Allocator.Temp);
			UnsafeUtility.MemCpy(original, indices, count * sizeof(uint));

			var references = ByClipClass ? (PackedClipBoxReferences*)References.GetUnsafeReadOnlyPtr() : null;
			var lights = ByProfile ? (TLight*)Lights.GetUnsafeReadOnlyPtr() : null;
			var flags = ByProfile ? (byte*)ProfileFlags.GetUnsafeReadOnlyPtr() : null;
			var flagCount = ByProfile ? ProfileFlags.Length : 0;

			for (var i = 0; i < count; i++)
			{
				var light = original[i];
				var clipClass = references != null ? ClipClasses.Of(references[light]) : DefaultClipClass;
				var flag = 0;
				if (lights != null)
				{
					var profile = lights[light].Profile;
					flag = profile < flagCount ? math.min(flags[profile], LightClasses.FlagCount - 1) : 0;
				}

				var key = LightClasses.Key(clipClass, flag);
				keys[i] = (byte)key;
				counts[key]++;
			}

			var offset = 0;
			for (var key = 0; key < LightClasses.Count; key++)
			{
				next[key] = offset;
				offset += counts[key];
			}

			for (var i = 0; i < count; i++)
				indices[next[keys[i]]++] = original[i];

			UnsafeUtility.Free(keys, Allocator.Temp);
			UnsafeUtility.Free(original, Allocator.Temp);
		}
	}
}
