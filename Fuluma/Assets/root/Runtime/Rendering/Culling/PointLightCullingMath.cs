using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Per-light tests shared by <see cref="PointLightCullingJob"/> (with LODs) and <see cref="PointLightCullingFastJob"/>
	/// (LOD0 only). A point light's volume is its bounding sphere (position and range, see
	/// <see cref="Data.PointLightCulling"/>), so the frustum test is exact with the sphere alone.
	/// </summary>
	internal static class PointLightCullingMath
	{
		/// <summary>
		/// Frustum test, LOD by screen size, then which shader pass draws the light (the inside pass draws with LOD0 whatever
		/// <paramref name="lod"/> says). <paramref name="large"/>: at least <see cref="PointLightCullingCamera.LargeThreshold"/>
		/// on screen.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static LightVisibility Classify(float4 sphere, in PointLightCullingCamera camera, out int lod, out bool large)
		{
			lod = 0;
			large = false;

			if (InFrustum(sphere, camera) == false)
				return LightVisibility.Culled;

			lod = SelectLod(sphere, camera, out large);
			return CameraNearProxy(sphere, camera, lod) ? LightVisibility.Inside : LightVisibility.Outside;
		}

		/// <summary>
		/// <see cref="Classify"/> with LOD0 for every light.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static LightVisibility ClassifyLod0(float4 sphere, in PointLightCullingCamera camera)
		{
			if (InFrustum(sphere, camera) == false)
				return LightVisibility.Culled;

			return CameraNearProxy(sphere, camera, 0) ? LightVisibility.Inside : LightVisibility.Outside;
		}

		/// <summary>
		/// Whether any part of the light's sphere may be inside the frustum. A dark light's radius
		/// (<see cref="Data.SpotLightCullingData.DarkRadius"/>) fails every plane.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool InFrustum(float4 sphere, in PointLightCullingCamera camera)
		{
			var side = camera.SideX * sphere.x + camera.SideY * sphere.y + camera.SideZ * sphere.z + camera.SideW;
			var depth = camera.DepthX * sphere.x + camera.DepthY * sphere.y + camera.DepthZ * sphere.z + camera.DepthW;
			return math.any(math.min(side, depth) < -sphere.w) == false;
		}

		/// <summary>
		/// Proxy LOD by screen size: the number of LOD thresholds the sphere falls below. Branch-free; distance is to the
		/// sphere's center (orthographic: 1).
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int SelectLod(float4 sphere, in PointLightCullingCamera camera, out bool large)
		{
			ScreenSizeTerms(sphere, camera, out var radiusSq, out var distanceSq);

			large = radiusSq >= camera.LargeThreshold * distanceSq;

			var belowA = radiusSq < camera.LodThresholdsA * distanceSq;
			var belowB = radiusSq < camera.LodThresholdsB * distanceSq;
			return math.csum(math.select(int4.zero, 1, belowA)) + math.csum(math.select(int4.zero, 1, belowB));
		}

		/// <summary>
		/// Whether the light is at least <see cref="PointLightCullingCamera.LargeThreshold"/> on screen.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsLarge(float4 sphere, in PointLightCullingCamera camera)
		{
			ScreenSizeTerms(sphere, camera, out var radiusSq, out var distanceSq);
			return radiusSq >= camera.LargeThreshold * distanceSq;
		}

		/// <summary>
		/// Whether the camera, padded by its near-plane corners, may touch the proxy of LOD <paramref name="lod"/> (a sphere
		/// of range × inflation around the light): then front faces can be missing or clipped by the near plane, and the
		/// light needs the inside pass (back faces, no depth test). Orthographic: whether the near plane may clip the proxy.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool CameraNearProxy(float4 sphere, in PointLightCullingCamera camera, int lod)
		{
			var proxyRadius = sphere.w * camera.Inflation(lod);

			if (camera.Orthographic)
				return math.dot(camera.NearPlane.xyz, sphere.xyz) + camera.NearPlane.w < proxyRadius;

			var reach = proxyRadius + camera.NearPadding;
			return math.lengthsq(camera.Position - sphere.xyz) <= reach * reach;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void ScreenSizeTerms(float4 sphere, in PointLightCullingCamera camera, out float radiusSq, out float distanceSq)
		{
			var offset = sphere.xyz - camera.Position;
			distanceSq = math.select(math.dot(offset, offset), 1f, camera.Orthographic);
			radiusSq = sphere.w * sphere.w;
		}
	}
}
