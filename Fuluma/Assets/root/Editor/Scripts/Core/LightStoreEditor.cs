using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Utils;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Collections.Specialized;
using Unity.Mathematics;
using UnityEditor;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Core
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: a size computed once.
	[NoAutoStaticsCleanup]
#endif
	[CustomEditor(typeof(LightStore))]
	internal class LightStoreEditor : UnityEditor.Editor
	{
		// Per slot: packed transform + packed light data + allocator metadata.
		private static readonly int SpotLightSlotSize =
			PackedTransformData.Size + PackedSpotLightData.Size + UnsafeSlotAllocator.PackedElementSize;

		// Per slot: packed transform (position and range) + packed light data + allocator metadata.
		private static readonly int PointLightSlotSize =
			PackedPointTransformData.Size + PackedPointLightData.Size + UnsafeSlotAllocator.PackedElementSize;

		// Per box index: packed box + shape + static placement + dynamic index + allocator metadata (the box array's lists).
		private static readonly int ClipBoxSlotSize = PackedClipBoxData.Size + UnsafeUtility.SizeOf<ClipBoxData>()
			+ UnsafeUtility.SizeOf<float4x4>() + sizeof(int) + UnsafeSlotAllocator.PackedElementSize;

		/// <inheritdoc/>
		public override void OnInspectorGUI()
		{
			DrawDefaultInspector();

			var store = (LightStore)target;

			if (store.IsAllocated == false)
			{
				EditorGUILayout.HelpBox("Store is not initialized.", MessageType.Info);
				return;
			}

			var staticSpotCapacity = store.StaticSpotLightCapacity;
			var dynamicSpotCapacity = store.DynamicSpotLightCapacity;
			var staticPointCapacity = store.StaticPointLightCapacity;
			var dynamicPointCapacity = store.DynamicPointLightCapacity;

			var clipBoxCapacity = store.ClipBoxCapacity;

			var totalByteSize = (long)(staticSpotCapacity + dynamicSpotCapacity) * SpotLightSlotSize
			                    + (long)(staticPointCapacity + dynamicPointCapacity) * PointLightSlotSize
			                    + (long)clipBoxCapacity * ClipBoxSlotSize;

			EditorGUI.BeginDisabledGroup(true);

			EditorGUILayout.LabelField("Epoch:", store.Epoch.ToString(), EditorStyles.boldLabel);
			EditorGUILayout.LabelField("Static spot lights (count/capacity):",
				string.Concat(store.StaticSpotLightCount, "/", staticSpotCapacity), EditorStyles.boldLabel);
			EditorGUILayout.LabelField("Dynamic spot lights (count/capacity):",
				string.Concat(store.DynamicSpotLightCount, "/", dynamicSpotCapacity), EditorStyles.boldLabel);
			EditorGUILayout.LabelField("Static point lights (count/capacity):",
				string.Concat(store.StaticPointLightCount, "/", staticPointCapacity), EditorStyles.boldLabel);
			EditorGUILayout.LabelField("Dynamic point lights (count/capacity):",
				string.Concat(store.DynamicPointLightCount, "/", dynamicPointCapacity), EditorStyles.boldLabel);
			EditorGUILayout.LabelField("Clip boxes (count/capacity):", string.Concat(store.ClipBoxCount, "/", clipBoxCapacity), EditorStyles.boldLabel);
			EditorGUILayout.LabelField("Light profiles (count/max):", string.Concat(store.ProfileCount, "/", LightStore.MaxProfiles),
				EditorStyles.boldLabel);
			EditorGUILayout.LabelField("CPU buffers memory usage:", FormatUtils.FormatByteSize(totalByteSize), EditorStyles.boldLabel);

			EditorGUI.EndDisabledGroup();
		}

		/// <inheritdoc/>
		public override bool RequiresConstantRepaint() => true;
	}
}
