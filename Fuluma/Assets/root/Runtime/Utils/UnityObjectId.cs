using System;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Utils
{
	/// <summary>
	/// A Unity object's identity in unmanaged data (native containers, jobs): its <c>EntityId</c> from Unity 6.3 on, its
	/// instance ID before. Kept in its own type, never cast to or from an integer. <see cref="None"/> stands for no object.
	/// </summary>
	internal readonly struct UnityObjectId : IEquatable<UnityObjectId>
	{
		/// <summary>
		/// No object.
		/// </summary>
		public static UnityObjectId None => default;

#if UNITY_6000_3_OR_NEWER
		private readonly UnityEngine.EntityId _id;
		private readonly bool _exists;

		private UnityObjectId(UnityEngine.EntityId id)
		{
			_id = id;
			_exists = true;
		}

		/// <summary>
		/// The identity of <paramref name="target"/>; <see cref="None"/> for null (or a destroyed object).
		/// </summary>
		public static UnityObjectId Of(Object target) => target != null ? new UnityObjectId(target.GetEntityId()) : None;

		public bool Equals(UnityObjectId other) => _exists == other._exists && (_exists == false || _id.Equals(other._id));

		public override int GetHashCode() => _exists ? _id.GetHashCode() : 0;
#else
		private readonly int _instanceId;
		private readonly bool _exists;

		private UnityObjectId(int instanceId)
		{
			_instanceId = instanceId;
			_exists = true;
		}

		/// <summary>
		/// The identity of <paramref name="target"/>; <see cref="None"/> for null (or a destroyed object).
		/// </summary>
		public static UnityObjectId Of(Object target) => target != null ? new UnityObjectId(target.GetInstanceID()) : None;

		public bool Equals(UnityObjectId other) => _exists == other._exists && (_exists == false || _instanceId == other._instanceId);

		public override int GetHashCode() => _exists ? _instanceId : 0;
#endif

		public bool IsNone => _exists == false;

		public override bool Equals(object obj) => obj is UnityObjectId other && Equals(other);

		public static bool operator ==(UnityObjectId a, UnityObjectId b) => a.Equals(b);

		public static bool operator !=(UnityObjectId a, UnityObjectId b) => a.Equals(b) == false;
	}
}
