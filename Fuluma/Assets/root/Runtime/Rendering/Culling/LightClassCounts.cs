using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// How many lights of one culling region fall in each light class (<see cref="LightClassJob{TLight}"/>), in the order
	/// the region holds them: by <see cref="LightClasses.Key"/> (clip class, then unflagged before flagged).
	/// </summary>
	internal unsafe struct LightClassCounts
	{
		private fixed int _counts[LightClasses.Count];

		public int this[int key]
		{
			readonly get
			{
				fixed (int* counts = _counts)
					return (uint)key < LightClasses.Count ? counts[key] : 0;
			}
			set
			{
				fixed (int* counts = _counts)
				{
					if ((uint)key < LightClasses.Count)
						counts[key] = value;
				}
			}
		}

		/// <summary>
		/// Every light in class <paramref name="key"/>: a region nothing ordered.
		/// </summary>
		public static LightClassCounts AllIn(int key, int count)
		{
			var result = default(LightClassCounts);
			result[key] = count;
			return result;
		}

		/// <summary>
		/// The counts within the region's first <paramref name="kept"/> lights (what culling kept), class by class.
		/// </summary>
		public readonly LightClassCounts Trimmed(int kept)
		{
			var result = default(LightClassCounts);
			for (var key = 0; key < LightClasses.Count; key++)
			{
				var count = math.min(this[key], kept);
				result[key] = count;
				kept -= count;
			}

			return result;
		}

		/// <summary>
		/// Lights before class <paramref name="key"/> in the region.
		/// </summary>
		public readonly int Before(int key)
		{
			var before = 0;
			for (var earlier = 0; earlier < key; earlier++)
				before += this[earlier];

			return before;
		}

		public override readonly string ToString()
		{
			var text = new System.Text.StringBuilder("(");
			for (var key = 0; key < LightClasses.Count; key++)
				text.Append(key == 0 ? "" : ", ").Append(this[key]);

			return text.Append(')').ToString();
		}
	}
}
