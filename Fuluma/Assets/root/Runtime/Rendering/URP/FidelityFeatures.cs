using System;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// Optional parts of how <see cref="FulumaRenderFeature"/> draws its lights; each trades quality against cost.
	/// </summary>
	[Flags]
	public enum FidelityFeatures
	{
		/// <summary>
		/// Every feature off.
		/// </summary>
		None = 0,

		/// <summary>
		/// Read the scene's depth so geometry hides the glow behind it and the glow stops at surfaces. Off: the lights
		/// ignore all geometry (their glow shows through walls, floors and characters), in exchange for no depth reads in
		/// the light shader, no depth texture, prepass or copy requested from URP, a light buffer without its depth
		/// downsample (always composited bilinearly; Light Buffer Timing has no effect) and, on tile-based GPUs, no split
		/// of URP's render pass. Off can also be slower: lights hidden behind geometry are shaded too, instead of being
		/// skipped. Changing it recreates the feature's pass.
		/// </summary>
		SceneDepth = 1 << 0,

		/// <summary>
		/// Limit lights by their clip boxes (Keep boxes such as rooms, Subtract boxes such as neighboring rooms). Costs
		/// nothing, and no GPU memory, while the store has no boxes. Off: boxes are ignored. Applies immediately.
		/// </summary>
		ClipBoxes = 1 << 1,

		/// <summary>
		/// Fade a light's glow out where its volume meets the camera's near clipping plane, which otherwise cuts it with a
		/// hard edge when the camera is close to the light. A few instructions on lights the camera is near or inside.
		/// Applies immediately.
		/// </summary>
		NearPlaneFade = 1 << 2,

		/// <summary>
		/// Pick a proxy mesh LOD per light by its size on screen. Off: every light uses LOD0, and culling skips LOD
		/// selection. Changing it recreates the feature's pass.
		/// </summary>
		[InspectorName("Spot Light LODs")]
		SpotLightLods = 1 << 16,

		/// <summary>
		/// Cancellation-free cone intersections, exact near the axis of lights with an outer angle past about 160 degrees
		/// (the default intersection leaves holes or speckles there, worse the farther the camera is). A few more
		/// instructions per pixel on every light. Applies immediately.
		/// </summary>
		WideConePrecision = 1 << 17,

		/// <summary>
		/// Pick a point light proxy mesh LOD per light by its size on screen. Off: every point light uses LOD0, and culling
		/// skips LOD selection. Changing it recreates the feature's passes.
		/// </summary>
		[InspectorName("Point Light LODs")]
		PointLightLods = 1 << 18,

		/// <summary>
		/// Accurate spot lights integrate the part of each ray inside the inner cone from the shared lookup table (the slice
		/// of the Scattering settings): two texture fetches, exact with Henyey-Greenstein scattering, cheaper than their
		/// quadrature. Off: the quadrature. Applies from the next frame.
		/// </summary>
		[InspectorName("Spot Light Lookup Table")]
		SpotLightLookupTable = 1 << 19,

		/// <summary>
		/// Point lights without a profile draw through the shared lookup table (the slice of the Scattering settings): two
		/// texture fetches, whatever the phase. Off: they draw in closed form, with no table slice for them (exact with
		/// isotropic scattering; Henyey-Greenstein adds samples of the phase, less accurate from an anisotropy of about
		/// 0.6). Profiled point lights always draw through the table. Applies from the next frame.
		/// </summary>
		[InspectorName("Point Light Lookup Table")]
		PointLightLookupTable = 1 << 20,

		/// <summary>
		/// Spot lights draw with their light profile (<c>LightStore.SetProfile</c>): through the lookup table with the
		/// profile's light model and, for a <c>SpotLightProfile</c>, its angular profile. Off: profiled spot lights draw
		/// like unprofiled ones (the Scattering settings), and builds strip the profiled variants. Applies from the next
		/// frame.
		/// </summary>
		[InspectorName("Spot Light Profiles")]
		SpotLightProfiles = 1 << 21,

		/// <summary>
		/// Spot light profiles with a two-color gradient draw it. Off (or with Spot Light Profiles off): they draw
		/// monochrome (the profile's own integral, in the light's color), and builds strip the two-color variants.
		/// Applies from the next frame.
		/// </summary>
		[InspectorName("Spot Light Profile Colors")]
		SpotLightProfileColors = 1 << 22,

		/// <summary>
		/// Point lights draw with their light profile (<c>LightStore.SetProfile</c>): through the lookup table with the
		/// profile's light model. Off: profiled point lights draw like unprofiled ones (the Scattering settings, through
		/// the table or in closed form as Point Light Lookup Table says), and builds strip what only they need. Applies
		/// from the next frame.
		/// </summary>
		[InspectorName("Point Light Profiles")]
		PointLightProfiles = 1 << 23,

		/// <summary>
		/// Point light profiles with a two-color gradient draw it. Off (or with Point Light Profiles off): they draw
		/// monochrome (the profile's own integral, in the light's color), and builds strip the two-color variants.
		/// Applies from the next frame.
		/// </summary>
		[InspectorName("Point Light Profile Colors")]
		PointLightProfileColors = 1 << 24
	}
}
