using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// How many lights of one culling region fall in each point light class (<see cref="PointLightClassJob"/>), in the order
	/// the region holds them: by <see cref="PointLightClassJob.Key"/> (clip class, then monochrome before colored).
	/// </summary>
	internal unsafe struct PointLightClassCounts
	{
		private fixed int _counts[PointLightClassJob.ClassCount];

		public int this[int key]
		{
			readonly get
			{
				fixed (int* counts = _counts)
					return (uint)key < PointLightClassJob.ClassCount ? counts[key] : 0;
			}
			set
			{
				fixed (int* counts = _counts)
				{
					if ((uint)key < PointLightClassJob.ClassCount)
						counts[key] = value;
				}
			}
		}

		/// <summary>
		/// Every light in class <paramref name="key"/>: a region nothing ordered.
		/// </summary>
		public static PointLightClassCounts AllIn(int key, int count)
		{
			var result = default(PointLightClassCounts);
			result[key] = count;
			return result;
		}

		/// <summary>
		/// The counts within the region's first <paramref name="kept"/> lights (what culling kept), class by class.
		/// </summary>
		public readonly PointLightClassCounts Trimmed(int kept)
		{
			var result = default(PointLightClassCounts);
			for (var key = 0; key < PointLightClassJob.ClassCount; key++)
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
			for (var key = 0; key < PointLightClassJob.ClassCount; key++)
				text.Append(key == 0 ? "" : ", ").Append(this[key]);

			return text.Append(')').ToString();
		}
	}
}
