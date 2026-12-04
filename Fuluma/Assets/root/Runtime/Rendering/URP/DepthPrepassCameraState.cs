using System.Runtime.InteropServices;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// What the rule reads from a camera, taken from whichever camera data the render path has. Fields are ordered
	/// by size, largest first.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	internal readonly struct DepthPrepassCameraState
	{
#if UNITY_6000_0_OR_NEWER
		public static DepthPrepassCameraState From(UniversalCameraData cameraData)
			=> new(cameraData.renderer, cameraData.isSceneViewCamera, cameraData.camera, cameraData.requiresDepthTexture,
				cameraData.renderType, cameraData.clearDepth, cameraData.targetTexture,
				cameraData.cameraTargetDescriptor.msaaSamples);
#endif

#if !UNITY_6000_3_OR_NEWER || (URP_COMPATIBILITY_MODE && !UNITY_6000_4_OR_NEWER)
		public static DepthPrepassCameraState From(in CameraData cameraData)
			=> new(cameraData.renderer, cameraData.isSceneViewCamera, cameraData.camera, cameraData.requiresDepthTexture,
				cameraData.renderType, cameraData.clearDepth, cameraData.targetTexture,
				cameraData.cameraTargetDescriptor.msaaSamples);
#endif

		public readonly RenderTexture TargetTexture;
		public readonly int CullingMask;
		public readonly CameraRenderType RenderType;
		public readonly Flags State;

		/// <summary>
		/// The camera target's MSAA sample count (1 to 8).
		/// </summary>
		public readonly byte MsaaSamples;

		private DepthPrepassCameraState(ScriptableRenderer renderer, bool isSceneView, Camera camera, bool requiresDepthTexture,
			CameraRenderType renderType, bool clearDepth, RenderTexture targetTexture, int msaaSamples)
		{
			TargetTexture = targetTexture;
			CullingMask = camera.cullingMask;
			RenderType = renderType;
			// Qualified: inside this struct, UniversalRenderer names the property.
			State = (renderer is UnityEngine.Rendering.Universal.UniversalRenderer ? Flags.UniversalRenderer : Flags.None)
			        | (isSceneView ? Flags.SceneView : Flags.None)
			        | (requiresDepthTexture ? Flags.RequiresDepthTexture : Flags.None)
			        | (clearDepth ? Flags.ClearDepth : Flags.None)
			        | (camera.cameraType == CameraType.Reflection ? Flags.Reflection : Flags.None);
			MsaaSamples = (byte)math.clamp(msaaSamples, 1, byte.MaxValue);
		}

		/// <summary>
		/// The camera renders with URP's Universal Renderer (not the 2D one).
		/// </summary>
		public bool UniversalRenderer => (State & Flags.UniversalRenderer) != 0;

		public bool IsSceneView => (State & Flags.SceneView) != 0;

		public bool RequiresDepthTexture => (State & Flags.RequiresDepthTexture) != 0;

		public bool ClearDepth => (State & Flags.ClearDepth) != 0;

		public bool IsReflection => (State & Flags.Reflection) != 0;

		/// <summary>
		/// The camera's yes/no properties, packed into one byte.
		/// </summary>
		[System.Flags]
		public enum Flags : byte
		{
			None = 0,
			UniversalRenderer = 1 << 0,
			SceneView = 1 << 1,
			RequiresDepthTexture = 1 << 2,
			ClearDepth = 1 << 3,
			Reflection = 1 << 4
		}
	}
}
