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
	/// One job per bucket of the pool, after its culling job: an in-place counting sort of the region's indices by
	/// <see cref="LightClasses.Key"/>, the counts per class written to <see cref="ClassCounts"/>. Burst compiles one
	/// job per light type (<typeparamref name="TLight"/>).
	/// </remarks>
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

			// In-place counting sort (American flag sort): count the classes, give each its range, then swap every light into
			// its class's range (once every class but the last holds only its own lights, the last does too).
			const int classCount = LightClasses.Count;
			var counts = stackalloc int[classCount];
			var next = stackalloc int[classCount];
			var end = stackalloc int[classCount];

			for (var key = 0; key < classCount; key++)
				counts[key] = 0;

			for (var i = start; i < start + count; i++)
				counts[KeyOf(Indices[i])]++;

			var offset = start;
			for (var key = 0; key < classCount; key++)
			{
				next[key] = offset;
				offset += counts[key];
				end[key] = offset;
			}

			for (var key = 0; key < classCount - 1; key++)
			{
				while (next[key] < end[key])
				{
					var index = Indices[next[key]];
					var target = KeyOf(index);

					if (target == key)
					{
						next[key]++;
						continue;
					}

					Indices[next[key]] = Indices[next[target]];
					Indices[next[target]++] = index;
				}
			}

			var result = default(LightClassCounts);
			for (var key = 0; key < classCount; key++)
				result[key] = counts[key];

			ClassCounts[slot] = result;
		}

		private int KeyOf(uint light)
		{
			var clipClass = ByClipClass ? ClipClasses.Of(References[(int)light]) : DefaultClipClass;
			var flag = 0;
			if (ByProfile)
			{
				var profile = Lights[(int)light].Profile;
				flag = profile < ProfileFlags.Length ? math.min(ProfileFlags[profile], LightClasses.FlagCount - 1) : 0;
			}

			return LightClasses.Key(clipClass, flag);
		}
	}
}
