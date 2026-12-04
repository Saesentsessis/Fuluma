#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif

#if FULUMA_RENDER_GRAPH
using System.Collections.Generic;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
#endif

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// What Fuluma's passes share about the camera being rendered: which light passes already prepared it, and each
	/// feature's light buffer decisions and early targets (<see cref="LightBufferOf"/>: one Fuluma feature's state is not
	/// another's).
	/// </summary>
	/// <remarks>
	/// RenderGraph path: an item of URP's per-camera <c>frameData</c> (<c>GetOrCreate</c>), which URP resets after each
	/// camera. Compatibility path: one instance the feature owns and resets per camera in <c>AddRenderPasses</c>
	/// (<see cref="FulumaRenderFeature"/>), which URP calls before running that camera's passes.
	/// </remarks>
	internal sealed class FulumaCameraContext
#if FULUMA_RENDER_GRAPH
		: ContextItem
#endif
	{
#if FULUMA_RENDER_GRAPH
		/// <summary>
		/// The light buffer state per light buffer pass (one per feature: several Fuluma features may draw the same camera),
		/// the first <see cref="_lightBufferCount"/> entries in use; the states are reused from camera to camera.
		/// </summary>
		private readonly List<object> _lightBufferOwners = new();

		private readonly List<LightBufferCameraState> _lightBufferStates = new();
		private int _lightBufferCount;

		/// <summary>
		/// The lookup tables imported into this camera's graph (<see cref="Lookup.LookupTableRegistry.Import"/>), the first
		/// <see cref="_importedCount"/> entries: every consumer of a table, of any feature, reads the one handle its pending
		/// bakes were recorded before.
		/// </summary>
		private readonly List<object> _importedTables = new();

		private readonly List<TextureHandle> _importedHandles = new();
		private int _importedCount;

		/// <summary>
		/// The handle <paramref name="table"/> was imported as for this camera, if it was.
		/// </summary>
		public bool TryGetImported(object table, out TextureHandle handle)
		{
			for (var i = 0; i < _importedCount; i++)
			{
				if (ReferenceEquals(_importedTables[i], table))
				{
					handle = _importedHandles[i];
					return true;
				}
			}

			handle = TextureHandle.nullHandle;
			return false;
		}

		/// <summary>
		/// Remembers <paramref name="table"/>'s handle for this camera.
		/// </summary>
		public void SetImported(object table, TextureHandle handle)
		{
			if (_importedCount == _importedTables.Count)
			{
				_importedTables.Add(null);
				_importedHandles.Add(TextureHandle.nullHandle);
			}

			_importedTables[_importedCount] = table;
			_importedHandles[_importedCount] = handle;
			_importedCount++;
		}

		/// <summary>
		/// The light buffer's per-camera decisions and early targets of the feature whose light buffer pass is
		/// <paramref name="owner"/>, cleared for each camera.
		/// </summary>
		public LightBufferCameraState LightBufferOf(object owner)
		{
			for (var i = 0; i < _lightBufferCount; i++)
			{
				if (ReferenceEquals(_lightBufferOwners[i], owner))
					return _lightBufferStates[i];
			}

			if (_lightBufferCount == _lightBufferStates.Count)
			{
				_lightBufferStates.Add(new LightBufferCameraState());
				_lightBufferOwners.Add(null);
			}

			var state = _lightBufferStates[_lightBufferCount];
			state.Clear();
			_lightBufferOwners[_lightBufferCount] = owner;
			_lightBufferCount++;
			return state;
		}
#endif

		/// <summary>
		/// Changes on every reset: a light pass remembers the generation it prepared (<see cref="IsCurrent"/>), since URP
		/// reuses the instance for the next camera.
		/// </summary>
		public int Generation { get; private set; }

		/// <summary>
		/// Whether <paramref name="context"/> and <paramref name="generation"/> (remembered from <see cref="Generation"/>)
		/// are this context's current camera.
		/// </summary>
		public bool IsCurrent(FulumaCameraContext context, int generation)
			=> ReferenceEquals(context, this) && generation == Generation;

		/// <summary>
		/// Forgets the camera (a new one starts).
		/// </summary>
#if FULUMA_RENDER_GRAPH
		public override void Reset()
#else
		public void Reset()
#endif
		{
			Generation++;
#if FULUMA_RENDER_GRAPH
			// The owners are forgotten (no reference to a disposed pass outlives the camera); the states are reused.
			for (var i = 0; i < _lightBufferCount; i++)
				_lightBufferOwners[i] = null;

			_lightBufferCount = 0;

			for (var i = 0; i < _importedCount; i++)
				_importedTables[i] = null;

			_importedCount = 0;
#endif
		}
	}
}
