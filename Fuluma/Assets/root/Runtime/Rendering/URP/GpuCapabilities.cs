using UnityEngine;
using UnityEngine.Rendering;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// What <see cref="GpuBufferTypes.Resolve"/> needs to know about the device: <see cref="Current"/> reads
	/// <see cref="SystemInfo"/>; tests build their own.
	/// </summary>
	internal readonly struct GpuCapabilities
	{
		public readonly GraphicsDeviceType DeviceType;
		public readonly bool SupportsInstancing;
		public readonly bool SupportsComputeShaders;
		public readonly int MaxComputeBufferInputsVertex;
		public readonly bool SupportsSetConstantBuffer;
		public readonly int MaxConstantBufferSize;
		public readonly int ConstantBufferOffsetAlignment;

		public GpuCapabilities(GraphicsDeviceType deviceType, bool supportsInstancing, bool supportsComputeShaders,
			int maxComputeBufferInputsVertex, bool supportsSetConstantBuffer, int maxConstantBufferSize,
			int constantBufferOffsetAlignment)
		{
			DeviceType = deviceType;
			SupportsInstancing = supportsInstancing;
			SupportsComputeShaders = supportsComputeShaders;
			MaxComputeBufferInputsVertex = maxComputeBufferInputsVertex;
			SupportsSetConstantBuffer = supportsSetConstantBuffer;
			MaxConstantBufferSize = maxConstantBufferSize;
			ConstantBufferOffsetAlignment = constantBufferOffsetAlignment;
		}

		public static GpuCapabilities Current => new(SystemInfo.graphicsDeviceType, SystemInfo.supportsInstancing,
			SystemInfo.supportsComputeShaders, SystemInfo.maxComputeBufferInputsVertex, SystemInfo.supportsSetConstantBuffer,
			SystemInfo.maxConstantBufferSize, SystemInfo.constantBufferOffsetAlignment);
	}
}
