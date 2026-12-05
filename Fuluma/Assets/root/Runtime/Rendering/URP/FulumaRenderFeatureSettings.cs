#if UNITY_EDITOR
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The settings a <see cref="FulumaRenderFeature"/>'s passes were last built or updated with (Editor only): an
	/// Inspector edit compares the new values against them and rebuilds the passes only when a setting that shapes them
	/// changed (<see cref="NeedsRebuild"/>); every other change is applied to the existing passes, as the property setters
	/// do. References are compared one by one; every value lives in unmanaged blocks compared as memory
	/// (<see cref="Same{T}"/>). No padding anywhere: eight references, then <see cref="Values"/>, whose 4-byte fields add
	/// up to a multiple of 8 bytes (<c>FulumaRenderFeatureSettingsTests</c> checks the sizes).
	/// </summary>
	internal struct FulumaRenderFeatureSettings
	{
		/// <summary>
		/// Whether going from <paramref name="previous"/> to <paramref name="current"/> needs new passes: a store or
		/// descriptor change, or a change in <see cref="FulumaRenderFeatureValues.Shape"/> (GPU buffer type, a light
		/// buffer scale moving to or from full resolution); the setters of all of these recreate the passes. Always when nothing was captured
		/// (<see cref="FulumaRenderFeatureShape.Captured"/> differs). The culling shader and backend are left out: only CPU
		/// culling exists, so they change nothing yet.
		/// </summary>
		public static bool NeedsRebuild(in FulumaRenderFeatureSettings previous, in FulumaRenderFeatureSettings current)
			=> previous.Store != current.Store
			   || previous.SpotLightDescriptor != current.SpotLightDescriptor
			   || previous.PointLightDescriptor != current.PointLightDescriptor
			   || Same(previous.Values.Shape, current.Values.Shape) == false;

		/// <summary>
		/// Whether <paramref name="a"/> and <paramref name="b"/> hold the same bytes. The value blocks are made of 4-byte
		/// fields only, so they have no padding to compare.
		/// </summary>
		public static unsafe bool Same<T>(T a, T b) where T : unmanaged => UnsafeUtility.MemCmp(&a, &b, sizeof(T)) == 0;

		// References that shape the passes.
		public LightStore Store;
		public SpotLightProxyArrayDescriptor SpotLightDescriptor;
		public PointLightProxyArrayDescriptor PointLightDescriptor;

		// Shaders: swapped into the existing materials unless a pass was built without one.
		public Shader SpotLightShader;
		public Shader PointLightShader;
		public Shader LightBufferShader;
		public ComputeShader LookupTableComputeShader;
		public Shader LookupTableRasterShader;

		/// <summary>
		/// Every setting that isn't a reference.
		/// </summary>
		public FulumaRenderFeatureValues Values;
	}
}
#endif
