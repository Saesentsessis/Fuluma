using System;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// One camera as point light culling sees it: its frustum, what decides which shader pass draws a visible light, and
	/// the screen sizes that pick its proxy LOD. The point light counterpart of <see cref="SpotLightCullingCamera"/>: the
	/// same frustum, padding and LOD thresholds, but one inflation per LOD instead of the spot proxy's shapes.
	/// </summary>
	internal struct PointLightCullingCamera
	{
		/// <summary>
		/// Most LODs <see cref="LodThresholdsA"/> and <see cref="LodThresholdsB"/> can tell apart (7 thresholds).
		/// </summary>
		public const int MaxLodCount = PointLightProxyArrayDescriptor.MaxLodCount;

		/// <summary>
		/// Builds the culling view of a camera from its matrices and the LOD settings.
		/// </summary>
		/// <param name="view">World to camera.</param>
		/// <param name="projection">Camera projection in Unity's GL convention (<c>Camera.projectionMatrix</c>).</param>
		/// <param name="position">Camera position in world space.</param>
		/// <param name="orthographic">Whether the projection is orthographic.</param>
		/// <param name="nearClipPlane">Near plane distance, for <see cref="NearPadding"/>.</param>
		/// <param name="lodScreenSizes">Per LOD, finest first, non-increasing: the smallest screen size (bounding-sphere
		/// diameter over screen height) drawn with it. One entry: a single LOD.</param>
		/// <param name="lodInflations">Per LOD: the factor its proxy mesh is scaled by beyond the light's range
		/// (<see cref="PointLightProxyLods.Inflations"/>).</param>
		/// <param name="largeLightScreenSize">Above 0: outside-pass lights at least this large on screen go to buckets of
		/// their own (see <see cref="LargeBucketOffset"/>).</param>
		/// <param name="nearFadeDistance">The near-plane fade distance while the fade is on, else 0 (see
		/// <see cref="SpotLightCullingCamera.Create"/>).</param>
		/// <exception cref="ArgumentException">No LOD, or not one inflation per screen size.</exception>
		public static PointLightCullingCamera Create(Matrix4x4 view, Matrix4x4 projection, Vector3 position, bool orthographic,
			float nearClipPlane, ReadOnlySpan<float> lodScreenSizes, ReadOnlySpan<float> lodInflations,
			float largeLightScreenSize = 0f, float nearFadeDistance = 0f)
		{
			if (lodScreenSizes.Length == 0 || lodInflations.Length != lodScreenSizes.Length)
				throw new ArgumentException("Every LOD needs a screen size and an inflation.");

			var clip = projection * view;
			float4 Row(int i) => clip.GetRow(i);

			// Gribb-Hartmann: -w <= x, y, z <= w in clip space.
			var left = Normalize(Row(3) + Row(0));
			var right = Normalize(Row(3) - Row(0));
			var bottom = Normalize(Row(3) + Row(1));
			var top = Normalize(Row(3) - Row(1));
			var near = Normalize(Row(3) + Row(2));
			var far = Normalize(Row(3) - Row(2));

			var tanHalfX = 1f / math.abs(projection.m00);
			var tanHalfY = 1f / math.abs(projection.m11);

			// The near rectangle's farthest corner at unit depth: an off-centre projection (a VR eye, lens shift) moves the
			// rectangle by m02 and m12, so its far corner lies beyond the centred half-extents.
			var cornerX = (1f + math.abs(projection.m02)) * tanHalfX;
			var cornerY = (1f + math.abs(projection.m12)) * tanHalfY;

			var camera = new PointLightCullingCamera
			{
				SideX = new float4(left.x, right.x, bottom.x, top.x),
				SideY = new float4(left.y, right.y, bottom.y, top.y),
				SideZ = new float4(left.z, right.z, bottom.z, top.z),
				SideW = new float4(left.w, right.w, bottom.w, top.w),
				DepthX = new float4(near.x, far.x, near.x, far.x),
				DepthY = new float4(near.y, far.y, near.y, far.y),
				DepthZ = new float4(near.z, far.z, near.z, far.z),
				DepthW = new float4(near.w, far.w, near.w, far.w),
				Position = position,
				Orthographic = orthographic,
				// A point at eye depth d inside the frustum is at most d * sqrt(1 + cornerX^2 + cornerY^2) from the camera.
				NearPadding = 1.05f * (nearClipPlane + nearFadeDistance) * math.sqrt(1f + cornerX * cornerX + cornerY * cornerY),
				NearPlane = near - new float4(0f, 0f, 0f, nearFadeDistance)
			};

			camera.SetLodThresholds(lodScreenSizes, tanHalfY);
			camera.SetLodInflations(lodInflations);
			camera.SetLargeThreshold(largeLightScreenSize, tanHalfY);
			return camera;
		}

		private static float4 Normalize(float4 plane) => plane / math.length(plane.xyz);

		/// <summary>
		/// As <see cref="SpotLightCullingCamera"/>: diameter over height is r / halfHeight, so a light is smaller than screen
		/// size s when r &lt; s * halfHeight. The last LOD and unused lanes have none (-1: never below).
		/// </summary>
		private static float Threshold(ReadOnlySpan<float> screenSizes, int lod, int lodCount, float halfHeightScale)
		{
			if (lod >= lodCount - 1)
				return -1f;

			var scaled = screenSizes[lod] * halfHeightScale;
			return scaled * scaled;
		}

		// Frustum planes, inward normals (n . x + w >= 0 inside), normalized, in SoA form: left, right, bottom and top; then
		// near, far, near, far (repeated to fill the lanes).
		public float4 SideX, SideY, SideZ, SideW;
		public float4 DepthX, DepthY, DepthZ, DepthW;
		public float3 Position;
		public bool Orthographic;

		/// <summary>
		/// Distance from the camera to the farthest corner of its near plane (or of the near-plane fade's end), plus 5%.
		/// </summary>
		public float NearPadding;

		/// <summary>
		/// Near plane (inward normal xyz, w), moved forward by the near-plane fade distance, for the orthographic
		/// inside/outside test.
		/// </summary>
		public float4 NearPlane;

		/// <summary>
		/// Number of proxy LODs (1 to <see cref="MaxLodCount"/>).
		/// </summary>
		public int LodCount;

		/// <summary>
		/// Switch sizes of LODs 0..3 and 4..6, scaled as in <see cref="SpotLightCullingCamera.LodThresholdsA"/>.
		/// </summary>
		public float4 LodThresholdsA, LodThresholdsB;

		/// <summary>
		/// Screen size from which an outside-pass light counts as large, scaled like <see cref="LodThresholdsA"/>.
		/// </summary>
		public float LargeThreshold;

		/// <summary>
		/// <see cref="LodCount"/> when large lights get buckets of their own (bucket <c>1 + LodCount + lod</c>), else 0.
		/// </summary>
		public int LargeBucketOffset;

		/// <summary>
		/// Per LOD (0..3, 4..7): how far its proxy reaches beyond the light's range (proxy radius = range × inflation).
		/// </summary>
		public float4 LodInflationA, LodInflationB;

		/// <summary>
		/// Inflation of LOD <paramref name="lod"/>.
		/// </summary>
		public readonly float Inflation(int lod) => math.select(LodInflationB[lod & 3], LodInflationA[lod & 3], lod < 4);

		private void SetLargeThreshold(float screenSize, float halfHeightScale)
		{
			var split = screenSize > 0f;
			var scaled = screenSize * halfHeightScale;

			LargeThreshold = split ? scaled * scaled : 0f;
			LargeBucketOffset = split ? LodCount : 0;
		}

		private void SetLodInflations(ReadOnlySpan<float> inflations)
		{
			// Lanes past the last LOD are never read; they repeat the last LOD.
			Span<float> lanes = stackalloc float[MaxLodCount];
			for (var lod = 0; lod < MaxLodCount; lod++)
				lanes[lod] = inflations[math.min(lod, inflations.Length - 1)];

			LodInflationA = new float4(lanes[0], lanes[1], lanes[2], lanes[3]);
			LodInflationB = new float4(lanes[4], lanes[5], lanes[6], lanes[7]);
		}

		private void SetLodThresholds(ReadOnlySpan<float> screenSizes, float halfHeightScale)
		{
			LodCount = math.clamp(screenSizes.Length, 1, MaxLodCount);

			LodThresholdsA = new float4(Threshold(screenSizes, 0, LodCount, halfHeightScale), Threshold(screenSizes, 1, LodCount, halfHeightScale),
				Threshold(screenSizes, 2, LodCount, halfHeightScale), Threshold(screenSizes, 3, LodCount, halfHeightScale));
			LodThresholdsB = new float4(Threshold(screenSizes, 4, LodCount, halfHeightScale), Threshold(screenSizes, 5, LodCount, halfHeightScale),
				Threshold(screenSizes, 6, LodCount, halfHeightScale), -1f);
		}
	}
}
