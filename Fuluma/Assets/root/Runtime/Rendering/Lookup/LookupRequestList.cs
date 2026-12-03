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
		/// <summary>
		/// One slice a consumer needs.
		/// </summary>
		public struct Request
		{
			public LookupTable Table;

			/// <summary>
			/// Who asks (<see cref="LookupTableRegistry"/>'s consumer ID) and for what (the consumer's own index, e.g. a
			/// profile index): a slice with this one asker whose key changes is re-keyed and rebaked in place.
			/// </summary>
			public int Consumer;

			public int Role;
			public LookupSliceKey Key;

			/// <summary>
			/// The profile behind <see cref="Key"/> (null: the Scattering settings), for the slice's description.
			/// </summary>
			public LightProfile Profile;

			/// <summary>
			/// Seconds the slice is kept once nothing asks for it.
			/// </summary>
			public float ReleaseDelay;
		}

		/// <summary>
		/// How one consumer wants a table baked.
		/// </summary>
		public struct TableSettings
		{
			public LookupTable Table;
			public LookupTableBaking Baking;
			public ComputeShader Compute;
			public Shader RasterShader;
			public LookupTableStrategy Strategy;
		}

		private readonly List<Request> _requests = new();
		private readonly List<TableSettings> _settings = new();

		/// <summary>
		/// The consumer the next calls are for (set by the registry).
		/// </summary>
		internal int Consumer { get; set; }

		public int Count => _requests.Count;

		public Request this[int index] => _requests[index];

		public int SettingsCount => _settings.Count;

		public TableSettings Settings(int index) => _settings[index];

		/// <summary>
		/// The current consumer needs <paramref name="table"/>'s slice for <paramref name="key"/> as its
		/// <paramref name="role"/>.
		/// </summary>
		public void Add(LookupTable table, int role, in LookupSliceKey key, LightProfile profile, float releaseDelay)
		{
			_requests.Add(new Request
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
			_settings.Add(new TableSettings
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
