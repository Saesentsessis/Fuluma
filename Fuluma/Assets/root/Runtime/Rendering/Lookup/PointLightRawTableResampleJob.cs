using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine.Experimental.Rendering;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// A Raw Table profile's texture resampled into a table slice on the CPU, straight from the texture's own pixel data
	/// (no managed copy): bilinear, texel centers to texel centers (as the GPU's Resample pass), from the red channel
	/// (accumulated from -90 degrees); the second channel is the row's last value minus it.
	/// </summary>
	[BurstCompile]
	internal struct PointLightRawTableResampleJob : IJob
	{
		/// <summary>
		/// How a texture of <paramref name="format"/> is read, for the uncompressed formats whose first channel is red:
		/// 32 and 16-bit floats, 8 and 16-bit normalized, with 1, 2 or 4 channels. False for every other format (compressed,
		/// packed, BGRA, integer): the caller bakes the profile's model instead.
		/// </summary>
		public static bool TryLayout(GraphicsFormat format, out Texel texel, out int stride)
		{
			switch (format)
			{
				case GraphicsFormat.R32_SFloat: texel = Texel.Float32; stride = 4; return true;
				case GraphicsFormat.R32G32_SFloat: texel = Texel.Float32; stride = 8; return true;
				case GraphicsFormat.R32G32B32A32_SFloat: texel = Texel.Float32; stride = 16; return true;
				case GraphicsFormat.R16_SFloat: texel = Texel.Float16; stride = 2; return true;
				case GraphicsFormat.R16G16_SFloat: texel = Texel.Float16; stride = 4; return true;
				case GraphicsFormat.R16G16B16A16_SFloat: texel = Texel.Float16; stride = 8; return true;
				case GraphicsFormat.R8_UNorm: case GraphicsFormat.R8_SRGB: texel = Texel.UNorm8; stride = 1; return true;
				case GraphicsFormat.R8G8_UNorm: case GraphicsFormat.R8G8_SRGB: texel = Texel.UNorm8; stride = 2; return true;
				case GraphicsFormat.R8G8B8A8_UNorm: case GraphicsFormat.R8G8B8A8_SRGB: texel = Texel.UNorm8; stride = 4; return true;
				case GraphicsFormat.R16_UNorm: texel = Texel.UNorm16; stride = 2; return true;
				case GraphicsFormat.R16G16_UNorm: texel = Texel.UNorm16; stride = 4; return true;
				case GraphicsFormat.R16G16B16A16_UNorm: texel = Texel.UNorm16; stride = 8; return true;
				default: texel = default; stride = 0; return false;
			}
		}

		/// <summary>
		/// The texture's mip 0 bytes (<c>Texture2D.GetPixelData&lt;byte&gt;(0)</c>).
		/// </summary>
		[ReadOnly] public NativeArray<byte> Source;

		public int Width;
		public int Height;

		/// <summary>
		/// Bytes per texel.
		/// </summary>
		public int Stride;

		public Texel Format;
		public int Rows;
		public int Columns;

		[WriteOnly] public NativeArray<half2> Values;

		/// <summary>
		/// The red channel of texel (<paramref name="x"/>, <paramref name="y"/>); <c>ReinterpretLoad</c> on a byte array takes
		/// a byte offset.
		/// </summary>
		private float Red(int x, int y)
		{
			var offset = (y * Width + x) * Stride;
			switch (Format)
			{
				case Texel.Float32: return Source.ReinterpretLoad<float>(offset);
				case Texel.Float16: return Source.ReinterpretLoad<half>(offset);
				case Texel.UNorm16: return Source.ReinterpretLoad<ushort>(offset) * (1f / 65535f);
				default: return Source[offset] * (1f / 255f);
			}
		}

		public void Execute()
		{
			for (var row = 0; row < Rows; row++)
			{
				var y = (float)row / math.max(Rows - 1, 1) * (Height - 1);
				var y0 = math.min((int)y, math.max(Height - 2, 0));
				var y1 = math.min(y0 + 1, Height - 1);
				var ty = y - y0;
				var total = math.lerp(Red(Width - 1, y0), Red(Width - 1, y1), ty);

				for (var column = 0; column < Columns; column++)
				{
					var x = (float)column / math.max(Columns - 1, 1) * (Width - 1);
					var x0 = math.min((int)x, math.max(Width - 2, 0));
					var x1 = math.min(x0 + 1, Width - 1);
					var tx = x - x0;

					var bottom = math.lerp(Red(x0, y0), Red(x1, y0), tx);
					var top = math.lerp(Red(x0, y1), Red(x1, y1), tx);
					var fromStart = math.lerp(bottom, top, ty);
					Values[row * Columns + column] = new half2(new half(fromStart), new half(total - fromStart));
				}
			}
		}

		/// <summary>
		/// How the red channel of a raw table texel is stored (it comes first in the texel).
		/// </summary>
		public enum Texel
		{
			Float32,
			Float16,
			UNorm8,
			UNorm16
		}
	}
}
