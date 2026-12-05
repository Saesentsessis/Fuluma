using System;
using Saesentsessis.Fuluma.Utils;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// What a render pass's proxy LOD mesh was built from: the descriptor asset (<see cref="UnityObjectId.None"/> for the
	/// built-in LODs), its contents when it was built, and the LOD count (1 with the LOD flag off). A rebuilt pass takes
	/// its predecessor's mesh when the keys are equal instead of building it again.
	/// </summary>
	internal readonly struct ProxyLodsKey : IEquatable<ProxyLodsKey>
	{
		public static ProxyLodsKey Of(SpotLightProxyArrayDescriptor descriptor, int lodCount)
			=> new(UnityObjectId.Of(descriptor), descriptor != null ? descriptor.ContentHash() : 0, lodCount);

		public static ProxyLodsKey Of(PointLightProxyArrayDescriptor descriptor, int lodCount)
			=> new(UnityObjectId.Of(descriptor), descriptor != null ? descriptor.ContentHash() : 0, lodCount);

		public readonly UnityObjectId Descriptor;
		public readonly int ContentHash;
		public readonly int LodCount;

		private ProxyLodsKey(UnityObjectId descriptor, int contentHash, int lodCount)
		{
			Descriptor = descriptor;
			ContentHash = contentHash;
			LodCount = lodCount;
		}

		public bool Equals(ProxyLodsKey other)
			=> Descriptor == other.Descriptor && ContentHash == other.ContentHash && LodCount == other.LodCount;

		public override bool Equals(object obj) => obj is ProxyLodsKey other && Equals(other);

		public override int GetHashCode() => HashCode.Combine(Descriptor, ContentHash, LodCount);

		public static bool operator ==(ProxyLodsKey a, ProxyLodsKey b) => a.Equals(b);

		public static bool operator !=(ProxyLodsKey a, ProxyLodsKey b) => a.Equals(b) == false;
	}
}
