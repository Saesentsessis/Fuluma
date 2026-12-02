using Saesentsessis.Fuluma.Data;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Orders every visible-light region of one point light pool by class, so each class draws with its own variant: the
	/// clip class (<see cref="ClipClassJob.ClipClass"/>, with clip boxes) and whether the light's profile draws with a
	/// two-color gradient (<see cref="ProfileColored"/>). Monochrome lights then draw with the variant they always had, with
	/// nothing of the colored path. Point lights' counterpart of <see cref="ClipClassJob"/>, which stays the spot lights'.
	/// </summary>
	/// <remarks>
	/// One job per bucket of the pool, after its culling job: an in-place counting sort of the region's indices by
	/// <see cref="Key"/>, the counts per class written to <see cref="ClassCounts"/>.
	/// </remarks>
	[BurstCompile(FloatMode = FloatMode.Fast, CompileSynchronously = true)]
	internal unsafe struct PointLightClassJob : IJobParallelFor
	{
		/// <summary>
		/// Monochrome and colored.
		/// </summary>
		public const int ColorCount = 2;

		public const int ClassCount = ClipClassJob.ClassCount * ColorCount;

		/// <summary>
		/// A class's position in a region: clip class first, then monochrome (0) before colored (1).
		/// </summary>
		public static int Key(int clipClass, bool colored) => clipClass * ColorCount + (colored ? 1 : 0);

		/// <summary>
		/// The pool's clip box references, when ordering by clip class (else every light counts as without boxes).
		/// </summary>
		[ReadOnly] public NativeArray<PackedClipBoxReferences> References;

		/// <summary>
		/// The pool's lights (their profile index), when ordering by color.
		/// </summary>
		[ReadOnly] public NativeArray<PackedPointLightData> Lights;

		/// <summary>
		/// Per profile index, 1 when it draws with a two-color gradient; indices past it are monochrome.
		/// </summary>
		[ReadOnly] public NativeArray<byte> ProfileColored;

		public bool ByClipClass;
		public bool ByColor;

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
		public NativeArray<PointLightClassCounts> ClassCounts;

		public int SlotStart;

		public void Execute(int bucket)
		{
			var slot = SlotStart + bucket;
			var start = RegionStarts[slot];
			var count = Counters[slot];

			// In-place counting sort (American flag sort), as ClipClassJob.
			var counts = stackalloc int[ClassCount];
			var next = stackalloc int[ClassCount];
			var end = stackalloc int[ClassCount];

			for (var key = 0; key < ClassCount; key++)
				counts[key] = 0;

			for (var i = start; i < start + count; i++)
				counts[KeyOf(Indices[i])]++;

			var offset = start;
			for (var key = 0; key < ClassCount; key++)
			{
				next[key] = offset;
				offset += counts[key];
				end[key] = offset;
			}

			for (var key = 0; key < ClassCount - 1; key++)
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

			var result = default(PointLightClassCounts);
			for (var key = 0; key < ClassCount; key++)
				result[key] = counts[key];

			ClassCounts[slot] = result;
		}

		private int KeyOf(uint light)
		{
			var clipClass = ByClipClass ? ClipClassJob.ClipClass(References[(int)light]) : DefaultClipClass;
			var colored = false;
			if (ByColor)
			{
				var profile = Lights[(int)light].Profile;
				colored = profile < ProfileColored.Length && ProfileColored[profile] != 0;
			}

			return Key(clipClass, colored);
		}
	}
}
