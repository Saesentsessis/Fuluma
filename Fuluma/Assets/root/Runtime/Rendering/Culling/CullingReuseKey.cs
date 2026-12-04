using System;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Everything a light pass's culling and its upload read: when a camera's key equals the pass's last one, the last
	/// result still holds and the pass reuses it (no culling job, no visible-index upload). Unmanaged, compared byte for
	/// byte: a camera that moved by the smallest amount culls again.
	/// </summary>
	/// <remarks>
	/// The store's <see cref="Core.LightStore.Generation"/> covers every light and clip box change, including the dynamic
	/// transform syncs (so a store with dynamic lights or boxes never reuses), and with it the light counts; the view and
	/// projection matrices cover the camera's position, projection type and near plane. The pass adds its own settings.
	/// One culler and visible-index buffer per pass serve every camera, so the camera must be the one culled last.
	/// Build a key with an object initializer (or from <c>default</c>): the comparison reads the padding too, which must be
	/// zero. The matrices first (128 B, so the camera's identity starts 8-aligned), then the rest by alignment.
	/// </remarks>
	internal struct CullingReuseKey : IEquatable<CullingReuseKey>
	{
		public Matrix4x4 View;
		public Matrix4x4 Projection;

		/// <summary>
		/// The camera's identity: its <c>EntityId</c> from Unity 6.3 on, its instance ID before.
		/// </summary>
#if UNITY_6000_3_OR_NEWER
		public EntityId Camera;
#else
		public int Camera;
#endif

		/// <summary>
		/// <see cref="Core.LightStore.Generation"/> and <see cref="Core.LightStore.Epoch"/>.
		/// </summary>
		public uint StoreGeneration;
		public uint StoreEpoch;

		/// <summary>
		/// The pass's culling settings: the large-light screen size (0 without the split), the near-fade padding, the cap
		/// on visible lights.
		/// </summary>
		public float LargeLightScreenSize;
		public float NearFadeCullingDistance;
		public int MaxVisibleLights;

		/// <summary>
		/// The upload's constant-buffer window size (0 with structured buffers).
		/// </summary>
		public int ConstantWindowBytes;

		/// <summary>
		/// Anything else of the pass's that culling reads (point lights: the colored profiles), as a version.
		/// </summary>
		public int PassVersion;

		/// <summary>
		/// The clip class partition, the upload's buffer path (records or indices), whether clip boxes are active (box
		/// tables).
		/// </summary>
		public bool PartitionByClipClass;
		public bool ConstantBuffers;
		public bool ClipBoxesActive;

		/// <summary>
		/// The identity a key stores for <paramref name="camera"/>.
		/// </summary>
#if UNITY_6000_3_OR_NEWER
		public static EntityId IdOf(Camera camera) => camera.GetEntityId();
#else
		public static int IdOf(Camera camera) => camera.GetInstanceID();
#endif

		public readonly unsafe bool Equals(CullingReuseKey other)
		{
			var self = this;
			return UnsafeUtility.MemCmp(&self, &other, UnsafeUtility.SizeOf<CullingReuseKey>()) == 0;
		}

		public override readonly bool Equals(object obj) => obj is CullingReuseKey other && Equals(other);

		public override readonly int GetHashCode() => HashCode.Combine(View, Projection, StoreGeneration, PassVersion);
	}
}
