using System.Collections.Generic;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// The slices and table settings the consumers state at one settle (<see cref="ILookupTableConsumer"/>). Reused from
	/// settle to settle: no allocation once its lists have grown.
	/// </summary>
	internal sealed class LookupRequestList
	{
		private readonly List<LookupSliceRequest> _requests = new();
		private readonly List<LookupTableBakeRequest> _settings = new();

		public int Count => _requests.Count;

		public LookupSliceRequest this[int index] => _requests[index];

		public int SettingsCount => _settings.Count;

		/// <summary>
		/// The consumer the next calls are for (set by the registry).
		/// </summary>
		internal int Consumer { get; set; }

		public LookupTableBakeRequest Settings(int index) => _settings[index];

		/// <summary>
		/// The current consumer needs <paramref name="table"/>'s slice for <paramref name="key"/> as its
		/// <paramref name="role"/>.
		/// </summary>
		public void Add(LookupTable table, int role, in LookupSliceKey key, LightProfile profile, float releaseDelay)
		{
			_requests.Add(new LookupSliceRequest
			{
				Table = table, Consumer = Consumer, Role = role, Key = key, Profile = profile, ReleaseDelay = releaseDelay
			});
		}

		/// <summary>
		/// How the current consumer wants <paramref name="table"/> baked: the table takes the best baking type and the first
		/// bake shaders any consumer gives, and <see cref="LookupTableStrategy.FewerRebuilds"/> if any consumer asks for it.
		/// </summary>
		public void Configure(LookupTable table, LookupTableBaking baking, ComputeShader compute, Shader rasterShader,
			LookupTableStrategy strategy)
		{
			_settings.Add(new LookupTableBakeRequest
			{
				Table = table, Baking = baking, Compute = compute, RasterShader = rasterShader, Strategy = strategy
			});
		}

		internal void Clear()
		{
			_requests.Clear();
			_settings.Clear();
		}
	}
}
