using System;
using System.Diagnostics;
using Saesentsessis.Fuluma.Profiling;
using Unity.Collections;
using Unity.Collections.Specialized;
using Unity.Mathematics;
using UnityEngine;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.Rendering;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// One table of the registry (<see cref="LookupTableRegistry"/>): a texture array with one slice per
	/// <see cref="LookupSliceKey"/> some consumer needs, shared by every consumer with the same <see cref="LookupTableKey"/>.
	/// Its layout (slice count, which key a slice holds, the texture itself) changes only when the registry settles, once
	/// per rendering context before any camera; a camera only uploads finished CPU bakes and records pending GPU bakes
	/// (<see cref="BeforeCamera"/>, the GPU bake methods).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Each slice counts the requests naming its key at the last settle. One whose count drops to 0 stays for the largest
	/// release delay its last askers gave, then is freed (at once on <see cref="LookupTableRegistry.ReleaseUnused"/>). A
	/// slice whose askers (consumer and role) all ask for one new key now (say, an anisotropy being dragged, by one feature
	/// or by several with the same settings) is re-keyed and rebaked in place instead of holding a second slice for the
	/// delay; if some of them stay or go elsewhere, the new key takes another slice.
	/// </para>
	/// <para>
	/// A slice is a stable ID of an <see cref="UnsafeSlotAllocator"/> (freed IDs reused, the latest first). The array's
	/// slice count follows the <see cref="LookupTableStrategy"/>; shrinking packs the IDs to 0..n-1 and the holder copies
	/// the moved slices. The texture and the bakes are the holder's (<see cref="PointLightChordTableHolder"/>), created when
	/// a camera first reads the table (a table read since the last settle is updated at the settle, any other at its next
	/// reader), dropped when no camera read it for its slices' release delay, and destroyed with no slice left.
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Immutable: a shader property ID.
	[NoAutoStaticsCleanup]
#endif
	internal sealed partial class LookupTable : IDisposable
	{
		/// <summary>
		/// An occupied slice's state, by slice (the allocator's ID).
		/// </summary>
		private struct SliceState
		{
			public LookupSliceKey Key;

			/// <summary>
			/// The allocator version of the ID.
			/// </summary>
			public int Version;

			/// <summary>
			/// Requests naming the key at this settle, and at the one before.
			/// </summary>
			public int Requests;

			public int PreviousRequests;

			/// <summary>
			/// When the requests dropped to 0, and the largest release delay of the last askers.
			/// </summary>
			public double UnusedSince;

			public float ReleaseDelay;

			/// <summary>
			/// The largest release delay of this settle's requests.
			/// </summary>
			public float SettleDelay;

			/// <summary>
			/// Re-keyed in this settle (its old key's re-keying chance is used up).
			/// </summary>
			public bool Rekeyed;
		}

		/// <summary>
		/// Where the previous askers of a slice went in this settle (<see cref="NoteMissing"/>): the key they ask for now
		/// and how many of them, or mixed when they ask for different keys.
		/// </summary>
		private struct Move
		{
			public LookupSliceKey Key;
			public int Count;
			public bool Mixed;
		}

		private const string CompatibilitySegmentsName = "_FulumaChordSegments";
		private static readonly int CompatibilitySegmentsId = Shader.PropertyToID(CompatibilitySegmentsName);

		private readonly LookupTableKey _key;

		private UnsafeSlotAllocator _ids;
		private NativeList<SliceState> _slots;
		private NativeHashMap<LookupSliceKey, int> _byKey;

		/// <summary>
		/// The slice each asker (consumer, role) was counted on, at this settle and at the previous one.
		/// </summary>
		private NativeHashMap<int2, int> _askers;
		private NativeHashMap<int2, int> _previousAskers;

		/// <summary>
		/// This settle's moves by previous slice (<see cref="NoteMissing"/>).
		/// </summary>
		private NativeHashMap<int, Move> _moves;

		/// <summary>
		/// What each slice is baked from, and whether it is baked (occupied), by slice: what the holder takes.
		/// </summary>
		private PointLightChordSlice[] _descriptions = Array.Empty<PointLightChordSlice>();

		private NativeList<bool> _used;
		private int _capacity;

		private PointLightChordTableHolder _holder;
		private ComputeShader _compute;
		private Shader _rasterShader;

		/// <summary>
		/// The bake shaders the holder was created with: a holder is recreated only when a shader it lacked arrives.
		/// </summary>
		private ComputeShader _holderCompute;
		private Shader _holderRasterShader;

		/// <summary>
		/// The baking type and strategy the consumers asked for at the last settle that configured the table.
		/// </summary>
		private LookupTableBaking _requestedBaking = LookupTableBaking.CPU;
		private LookupTableStrategy _strategy = LookupTableStrategy.LeastMemory;

		/// <summary>
		/// This settle's aggregate of the consumers' settings (<see cref="Configure"/>).
		/// </summary>
		private bool _configured;
		private LookupTableBaking _settleBaking;
		private LookupTableStrategy _settleStrategy;

		/// <summary>
		/// A key took a slice in this settle (new, free or re-keyed): consumers re-read <see cref="SliceOf"/>.
		/// </summary>
		private bool _keysMoved;

		/// <summary>
		/// Something the texture is baked from changed since the holder last took it: a slice's layout or description (its
		/// model, profile or profile version), the baking type. Set by the settle, cleared by the holder update.
		/// </summary>
		private bool _holderDirty;

		/// <summary>
		/// A camera read the table since the last settle, and when it last did (seconds).
		/// </summary>
		private bool _readSinceSettle;
		private double _lastRead;

		internal LookupTable(in LookupTableKey key)
		{
			_key = key;
			_ids = new UnsafeSlotAllocator(4, Allocator.Persistent);
			_slots = new NativeList<SliceState>(4, Allocator.Persistent);
			_byKey = new NativeHashMap<LookupSliceKey, int>(4, Allocator.Persistent);
			_used = new NativeList<bool>(4, Allocator.Persistent);
			_askers = new NativeHashMap<int2, int>(4, Allocator.Persistent);
			_previousAskers = new NativeHashMap<int2, int>(4, Allocator.Persistent);
			_moves = new NativeHashMap<int, Move>(4, Allocator.Persistent);
		}

		public LookupTableKey Key => _key;

		/// <summary>
		/// The table's rows (columns are twice that): what <see cref="PointLightChordTable.ShaderScale"/> addresses.
		/// </summary>
		public int Rows => _key.Rows;

		/// <summary>
		/// Whether this is a colored table (<see cref="LookupTableKind.PointColored"/>): RGBA16F, chord and Blend-weighted halves.
		/// </summary>
		public bool Colored => _key.Kind == LookupTableKind.PointColored;

		/// <summary>
		/// The texture array the light shaders sample, or null while no slice exists or no camera has read the table yet
		/// (<see cref="BeforeCamera"/> creates it) or for its release delay. Its content may still be on the way: a camera
		/// reading it uploads or records the bakes first.
		/// </summary>
		public Texture Texture => _holder?.Table;

		/// <summary>
		/// What bakes the table (never a type the device can't do), or the requested type before the texture exists.
		/// </summary>
		public LookupTableBaking Baking => _holder != null && _holder.Table != null ? _holder.Baking : _requestedBaking;

		/// <summary>
		/// Slices the array has (occupied or free).
		/// </summary>
		public int Capacity => _capacity;

		/// <summary>
		/// Occupied slices: asked for now, or within their release delay.
		/// </summary>
		public int Occupied => _ids.IsCreated ? _ids.Length : 0;

		/// <summary>
		/// Changes whenever a slice moves, changes key, appears or goes, or the texture is recreated: a consumer re-reads
		/// <see cref="SliceOf"/> and rebinds when it differs from the version it last saw.
		/// </summary>
		public int LayoutVersion { get; private set; }

		/// <summary>
		/// Consumers holding the table (<see cref="LookupTableRegistry.Acquire"/>); unheld tables go at the next settle.
		/// </summary>
		internal int AcquireCount { get; set; }

		/// <summary>
		/// The holder (tests), or null before a camera read a table with slices.
		/// </summary>
		internal PointLightChordTableHolder Holder => _holder;

		/// <summary>
		/// Each slice's key and last settle's request count (test messages).
		/// </summary>
		internal string DescribeSlices()
		{
			var text = new System.Text.StringBuilder($"{_key}: capacity {_capacity}, layout {LayoutVersion}");
			for (var slice = 0; slice < _slots.Length; slice++)
			{
				if (IsOccupied(slice))
					text.Append($"; [{slice}] {_slots[slice].Key} x{_slots[slice].Requests} (was x{_slots[slice].PreviousRequests}{(_slots[slice].Rekeyed ? ", re-keyed" : "")})");
			}

			return text.ToString();
		}

		/// <summary>
		/// The slice holding <paramref name="key"/>, or -1 when it has none (not asked for at the last settle, nor kept).
		/// </summary>
		public int SliceOf(in LookupSliceKey key) => _byKey.IsCreated && _byKey.TryGetValue(key, out var slice) ? slice : -1;

		/// <summary>
		/// Before a camera draws with the table (every reader goes through it: <see cref="LookupTableRegistry.Import"/>,
		/// <see cref="BakeOnGpu"/>, the consumers' bindings): brings the texture up to date with the settle if the settle
		/// left it to the first reader (the table was not read since the settle before: created and its bakes started now,
		/// so a feature no camera draws never gets one), finishes and uploads the CPU bakes in flight, and recreates a
		/// render texture that lost its content (its slices then bake again). <see cref="LayoutVersion"/> changes when the
		/// texture is new.
		/// </summary>
		public void BeforeCamera()
		{
			_readSinceSettle = true;
			_lastRead = Time.realtimeSinceStartupAsDouble;
			if (HolderOutOfDate)
			{
				_holderDirty = false;
				if (UpdateHolder())
					LayoutVersion++;
			}

			_holder?.BeforeCamera();
		}

		/// <summary>
		/// Records the GPU bakes the table still needs into <paramref name="cmd"/> (Compatibility path: the command buffer of
		/// a pass's camera setup, which runs before any pass of the camera). Each slice is marked baked when recorded, so a
		/// second call for the same camera records nothing.
		/// </summary>
		public void BakeOnGpu(CommandBuffer cmd)
		{
			BeforeCamera();
			var holder = _holder;
			if (holder == null || holder.Table == null || holder.Baking == LookupTableBaking.CPU)
				return;

			if (holder.GpuBakePending == false)
				return;

			var table = (RenderTexture)holder.Table;
			var compute = holder.Baking == LookupTableBaking.PreferGPUCompute;
			var segmentsAllocated = false;

			using (new ProfilingScope(cmd, FulumaProfiling.PointLookupTableSampler))
			{
				for (var slice = 0; slice < holder.SliceCount; slice++)
				{
					if (holder.IsGpuBakePending(slice) == false)
						continue;

					var description = holder.Slice(slice);
					var curve = description.Source == LightProfileSource.Curve;
					if (description.Source == LightProfileSource.RawTable)
					{
						PointLightChordTableGpuBaker.Resample(cmd, holder.RasterMaterial, holder.Properties, table, slice,
							description.RawTexture, description.RawGradientTexture);
					}
					else if (compute)
					{
						PointLightChordTableGpuBaker.BakeCompute(cmd, holder.Compute, table, slice, description.Model, holder.Curves, curve,
							holder.Colored);
					}
					else
					{
						if (segmentsAllocated == false)
						{
							cmd.GetTemporaryRT(CompatibilitySegmentsId, table.width, table.height, 0, FilterMode.Point,
								PointLightChordTableGpuBaker.SegmentsFormatFor(holder.Colored));
							segmentsAllocated = true;
						}

						PointLightChordTableGpuBaker.BakeTriangle(cmd, holder.RasterMaterial, holder.Properties, CompatibilitySegmentsId,
							table, slice, description.Model, holder.Curves, curve);
					}

					holder.MarkGpuBaked(slice);
				}
			}

			if (segmentsAllocated)
				cmd.ReleaseTemporaryRT(CompatibilitySegmentsId);
		}

		public void Dispose()
		{
			_holder?.Dispose();
			_holder = null;

			if (_ids.IsCreated)
				_ids.Dispose();

			if (_slots.IsCreated)
				_slots.Dispose();

			if (_byKey.IsCreated)
				_byKey.Dispose();

			if (_used.IsCreated)
				_used.Dispose();

			if (_askers.IsCreated)
				_askers.Dispose();

			if (_previousAskers.IsCreated)
				_previousAskers.Dispose();

			if (_moves.IsCreated)
				_moves.Dispose();
		}

		/// <summary>
		/// Finishes the holder's CPU bakes in flight (code reload: no job may outlive the code that owns its memory).
		/// </summary>
		internal void CompleteJobs() => _holder?.CompleteCpuBakes();

		// ----------------------------------------------------------------------------------------------------------------
		// Settle (LookupTableRegistry)

		/// <summary>
		/// Starts a settle: every slice's request count moves to the previous one.
		/// </summary>
		internal void BeginSettle()
		{
			for (var slice = 0; slice < _slots.Length; slice++)
			{
				ref var state = ref _slots.ElementAt(slice);
				state.PreviousRequests = state.Requests;
				state.Requests = 0;
				state.SettleDelay = 0f;
				state.Rekeyed = false;
			}

			(_askers, _previousAskers) = (_previousAskers, _askers);
			_askers.Clear();
			_moves.Clear();
			_configured = false;
		}

		/// <summary>
		/// One consumer's settings for this settle: the best baking type and <see cref="LookupTableStrategy.FewerRebuilds"/>
		/// win, and the first bake shaders given are kept.
		/// </summary>
		internal void Configure(in LookupRequestList.TableSettings settings)
		{
			if (_configured == false)
			{
				_configured = true;
				_settleBaking = settings.Baking;
				_settleStrategy = settings.Strategy;
			}
			else
			{
				_settleBaking = (LookupTableBaking)math.min((int)_settleBaking, (int)settings.Baking);
				_settleStrategy = (LookupTableStrategy)math.min((int)_settleStrategy, (int)settings.Strategy);
			}

			if (_compute == null && settings.Compute != null)
				_compute = settings.Compute;

			if (_rasterShader == null && settings.RasterShader != null)
				_rasterShader = settings.RasterShader;
		}

		/// <summary>
		/// Counts <paramref name="request"/> on the slice holding its key.
		/// </summary>
		/// <returns>False when no slice holds it yet (<see cref="Add"/>).</returns>
		internal bool TryCount(in LookupRequestList.Request request)
		{
			if (_byKey.TryGetValue(request.Key, out var slice) == false)
				return false;

			Count(slice, request);
			return true;
		}

		/// <summary>
		/// Notes, before any <see cref="Add"/> of this settle, a request whose key no slice holds: if its asker was counted
		/// on a slice at the last settle, that slice's askers moved (see <see cref="Add"/>).
		/// </summary>
		internal void NoteMissing(in LookupRequestList.Request request)
		{
			if (_previousAskers.TryGetValue(new int2(request.Consumer, request.Role), out var previous) == false)
				return;

			if (_moves.TryGetValue(previous, out var move) == false)
			{
				_moves[previous] = new Move { Key = request.Key, Count = 1 };
				return;
			}

			move.Mixed |= move.Key.Equals(request.Key) == false;
			move.Count++;
			_moves[previous] = move;
		}

		/// <summary>
		/// A slice for a key no slice holds: the slice its asker was counted on at the last settle when every asker of that
		/// slice moved to this key (an anisotropy dragged, by one feature or by several with the same settings: re-keyed,
		/// rebaked in place), else a free or new one.
		/// </summary>
		internal void Add(in LookupRequestList.Request request)
		{
			var slice = -1;
			if (_previousAskers.TryGetValue(new int2(request.Consumer, request.Role), out var previous) && IsOccupied(previous) &&
			    _moves.TryGetValue(previous, out var move) && move.Mixed == false)
			{
				var state = _slots[previous];
				if (state.Requests == 0 && state.Rekeyed == false && move.Count == state.PreviousRequests)
					slice = previous;
			}

			if (slice >= 0)
			{
				ref var state = ref _slots.ElementAt(slice);
				_byKey.Remove(state.Key);
				state.Key = request.Key;
				state.Rekeyed = true;
				_byKey[request.Key] = slice;
			}
			else
			{
				slice = Allocate(request.Key);
			}

			_keysMoved = true;

			Count(slice, request);
		}

		/// <summary>
		/// Ends a settle at time <paramref name="now"/> (seconds): frees the slices unasked for past their delay (all of them
		/// with <paramref name="releaseUnused"/>), sizes the array, describes the slices and brings the holder up to date.
		/// </summary>
		/// <returns>Whether the layout changed (<see cref="LayoutVersion"/>).</returns>
		internal bool FinishSettle(double now, bool releaseUnused)
		{
			if (_configured)
			{
				_holderDirty |= _requestedBaking != _settleBaking;
				_requestedBaking = _settleBaking;
				_strategy = _settleStrategy;
			}

			var changed = _keysMoved;
			_keysMoved = false;
			changed |= ReleaseUnused(now, releaseUnused);
			changed |= SettleCapacity(releaseUnused);
			_holderDirty |= changed;

			// A table a camera read since the last settle is brought up to date now (only when something changed), so its
			// CPU bakes run while the frame starts; any other waits for its first reader (no texture for a feature no camera
			// draws), and one unread for its slices' release delay lets its texture go (the slices stay: the next reader
			// rebakes them).
			var read = _readSinceSettle;
			_readSinceSettle = false;
			if (read || _capacity == 0)
			{
				if (HolderOutOfDate)
				{
					_holderDirty = false;
					changed |= UpdateHolder();
				}
			}
			else
			{
				changed |= DropIdleTexture(now);
			}

			if (changed)
				LayoutVersion++;

			return changed;
		}

		/// <summary>
		/// Lets the texture go when no camera read the table for the largest release delay of its slices.
		/// </summary>
		/// <returns>Whether the texture went.</returns>
		private bool DropIdleTexture(double now)
		{
			if (_holder == null || now - _lastRead < LargestReleaseDelay())
				return false;

			_holder.Dispose();
			_holder = null;
			return true;
		}

		private unsafe float LargestReleaseDelay()
		{
			var delay = 0f;
			for (var dense = 0; dense < _ids.Length; dense++)
				delay = math.max(delay, _slots[_ids.MetaPtr[dense].ReverseId].ReleaseDelay);

			return delay;
		}

		private void Count(int slice, in LookupRequestList.Request request)
		{
			ref var state = ref _slots.ElementAt(slice);
			state.Requests++;
			state.SettleDelay = math.max(state.SettleDelay, request.ReleaseDelay);
			state.ReleaseDelay = state.SettleDelay;
			_askers[new int2(request.Consumer, request.Role)] = slice;

			EnsureDescriptions(slice + 1);
			var description = Describe(request);
			if (_descriptions[slice].Equals(description) == false)
			{
				_descriptions[slice] = description;
				_holderDirty = true;
			}
		}

		/// <summary>
		/// What a request's slice is baked from: its key's model in this table's column layout, with the profile.
		/// </summary>
		private PointLightChordSlice Describe(in LookupRequestList.Request request)
		{
			var key = request.Key;
			var model = new PointLightChordModel(key.Anisotropy, key.Falloff, key.Glare, _key.Columns);
			return new PointLightChordSlice(model, request.Profile, Colored);
		}

		private void EnsureDescriptions(int length)
		{
			if (_descriptions.Length >= length)
				return;

			var size = math.max(4, math.ceilpow2(length));
			Array.Resize(ref _descriptions, size);
			_used.Resize(size, NativeArrayOptions.ClearMemory);
		}

		private bool IsOccupied(int slice) => slice < _slots.Length && _ids.IsValid(slice, _slots[slice].Version);

		private int Allocate(in LookupSliceKey key)
		{
			var slice = _ids.Allocate(out var version);
			if (slice >= _slots.Length)
				_slots.Resize(slice + 1, NativeArrayOptions.ClearMemory);

			_slots[slice] = new SliceState { Key = key, Version = version };
			_byKey[key] = slice;
			return slice;
		}

		/// <summary>
		/// Frees every occupied slice nothing asked for in this settle once its delay has passed, walking the allocator's
		/// dense side from the end (a release swaps the last one in). A slice just dropped starts its delay now.
		/// </summary>
		private unsafe bool ReleaseUnused(double now, bool releaseUnused)
		{
			var changed = false;
			for (var dense = _ids.Length - 1; dense >= 0; dense--)
			{
				var slice = _ids.MetaPtr[dense].ReverseId;
				ref var state = ref _slots.ElementAt(slice);
				if (state.Requests > 0)
					continue;

				if (state.PreviousRequests > 0)
					state.UnusedSince = now;

				if (releaseUnused == false && now - state.UnusedSince < state.ReleaseDelay)
					continue;

				_ids.Release(slice, state.Version, out _, out _);
				_byKey.Remove(state.Key);
				_descriptions[slice] = default;
				changed = true;
			}

			return changed;
		}

		/// <summary>
		/// Sizes the array for the occupied slices: <see cref="LookupTableStrategy.LeastMemory"/> exactly, else the next power
		/// of two, shrinking only once a quarter or less is used (or on an explicit release); always enough for the highest
		/// occupied slice, unless the IDs are packed first (<see cref="Pack"/>) because the target is smaller.
		/// </summary>
		private bool SettleCapacity(bool releaseUnused)
		{
			var occupied = Occupied;
			int target;
			if (_strategy == LookupTableStrategy.LeastMemory)
			{
				target = occupied;
			}
			else
			{
				var fit = occupied == 0 ? 0 : math.ceilpow2(occupied);
				target = occupied > _capacity || releaseUnused || occupied * 4 <= _capacity ? fit : math.max(_capacity, fit);
			}

			var packed = false;
			if (HighestOccupied() + 1 > target)
			{
				Pack();
				packed = true;
			}

			if (target == _capacity)
				return packed;

			_capacity = target;
			return true;
		}

		private unsafe int HighestOccupied()
		{
			var highest = -1;
			for (var dense = 0; dense < _ids.Length; dense++)
				highest = math.max(highest, _ids.MetaPtr[dense].ReverseId);

			return highest;
		}

		/// <summary>
		/// Moves the occupied slices to 0..n-1, in slice order, descriptions and askers with them: compacted in place (a
		/// slice only moves down), then given IDs by a new allocator, whose fresh IDs come out in order. Runs only when the
		/// array shrinks below the highest occupied slice.
		/// </summary>
		private void Pack()
		{
			var moved = new NativeArray<int>(_slots.Length, Allocator.Temp);
			var count = 0;
			for (var slice = 0; slice < _slots.Length; slice++)
			{
				moved[slice] = -1;
				if (IsOccupied(slice) == false)
					continue;

				moved[slice] = count;
				_slots[count] = _slots[slice];
				_descriptions[count] = _descriptions[slice];
				count++;
			}

			// The askers follow their slices (the next settle's re-keying reads them).
			using (var askers = _askers.GetKeyValueArrays(Allocator.Temp))
			{
				for (var i = 0; i < askers.Length; i++)
					_askers[askers.Keys[i]] = moved[askers.Values[i]];
			}

			moved.Dispose();

			Array.Clear(_descriptions, count, _descriptions.Length - count);
			_slots.Resize(count, NativeArrayOptions.UninitializedMemory);
			_byKey.Clear();
			_ids.Dispose();
			_ids = new UnsafeSlotAllocator(math.max(4, count), Allocator.Persistent);
			for (var slice = 0; slice < count; slice++)
			{
				ref var state = ref _slots.ElementAt(slice);
				var id = _ids.Allocate(out state.Version);
				CheckPackedId(id, slice);
				_byKey[state.Key] = slice;
			}
		}

		[Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS"), Conditional("UNITY_EDITOR")]
		private static void CheckPackedId(int id, int slice)
		{
			if (id != slice)
				throw new InvalidOperationException($"A fresh slot allocator gave ID {id} for slice {slice}.");
		}

		/// <summary>
		/// Hands the slices to the holder (created on the first update with a slice): every occupied slice is baked, asked
		/// for or within its delay; the rest of the array is unused.
		/// </summary>
		/// <returns>Whether the holder's texture is new or gone.</returns>
		private bool UpdateHolder()
		{
			if (_capacity == 0 && _holder == null)
				return false;

			HolderUpdates++;

			EnsureDescriptions(_capacity);
			for (var slice = 0; slice < _capacity; slice++)
				_used[slice] = IsOccupied(slice);

			if (_holder == null || HolderLacksShaders())
			{
				_holder?.Dispose();
				_holder = new PointLightChordTableHolder(_compute, _rasterShader, Colored);
				_holderCompute = _compute;
				_holderRasterShader = _rasterShader;
			}

			using var profilerScope = FulumaProfiling.PointLookupBake.Auto();
			var textureChanged = _holder.Update(_key.Rows, new ReadOnlySpan<PointLightChordSlice>(_descriptions, 0, _capacity),
				UsedSpan(), _requestedBaking);

			// No slice left: the texture is gone, and the holder with it (the next slice creates one).
			if (_capacity == 0)
			{
				_holder.Dispose();
				_holder = null;
			}

			return textureChanged;
		}

		/// <summary>
		/// Whether the holder must take the slices again: they changed, bake shaders it lacks arrived, or it has no texture
		/// for slices (never read yet, or dropped while idle) or one without slices.
		/// </summary>
		private bool HolderOutOfDate => _holderDirty || (_holder == null ? _capacity > 0 : _capacity == 0 || HolderLacksShaders());

		/// <summary>
		/// Holder updates so far (tests: an unchanged table is not updated).
		/// </summary>
		internal int HolderUpdates { get; private set; }

		private unsafe ReadOnlySpan<bool> UsedSpan() => new(_used.GetUnsafeReadOnlyPtr(), _capacity);

		/// <summary>
		/// Whether bake shaders arrived since the holder was created without them (a consumer that has them joined).
		/// </summary>
		private bool HolderLacksShaders()
			=> (_holderCompute == null && _compute != null) || (_holderRasterShader == null && _rasterShader != null);
	}
}
