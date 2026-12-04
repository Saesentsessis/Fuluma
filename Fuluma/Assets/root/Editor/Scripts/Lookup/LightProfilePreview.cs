using System.Collections.Generic;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Lookup
{
#if UNITY_6000_5_OR_NEWER
	// Preview cache: cleared (textures destroyed) before every code reload and when it grows past its limit.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// Previews of point light chord table slices for the Inspector: a slice baked on the CPU (columns = the angle along the
	/// ray, left to right; rows = the distance from the lamp, bottom to top; twice as many columns as rows), normalized to
	/// its brightest value with a square-root tone so faint parts show. A colored slice is tinted: the core color times the
	/// chord integral plus the edge color's difference times the Blend-weighted one, as the shaders mix them. A Raw Table
	/// profile previews its own texture.
	/// </summary>
	/// <remarks>
	/// Cached per slice description (profile and its versions, light model), size and, for a colored slice, its two
	/// colors, so a preview bakes once per change.
	/// </remarks>
	internal static class LightProfilePreview
	{
		/// <summary>
		/// Rows of the small previews (the light's profile field, the search list); the columns follow the table's 2:1 shape.
		/// </summary>
		public const int Rows = 16;

		/// <summary>
		/// Rows of the Light Profile Inspector's preview.
		/// </summary>
		public const int InspectorRows = 96;

		/// <summary>
		/// Cached previews before the cache is emptied (old versions of edited profiles pile up otherwise).
		/// </summary>
		private const int MaxCached = 64;

		/// <summary>
		/// Columns of the small previews.
		/// </summary>
		public static readonly int Columns = PointLightChordTable.ColumnsFor(Rows);

		private static readonly Dictionary<(PointLightChordSlice Slice, int Rows, Color Core, Color Edge), Texture2D> Cache = new();

		/// <summary>
		/// The preview of <paramref name="slice"/> at <paramref name="rows"/> rows: a Raw Table profile's texture, else a
		/// cached CPU bake.
		/// </summary>
		public static Texture2D Get(in PointLightChordSlice slice, int rows = Rows)
		{
			if (slice.Source == LightProfileSource.RawTable)
				return slice.Profile.RawTable;

			var key = (slice, rows, slice.Colored ? slice.Profile.CoreColor : default, slice.Colored ? slice.Profile.EdgeColor : default);
			if (Cache.TryGetValue(key, out var preview) && preview != null)
				return preview;

			if (Cache.Count >= MaxCached)
				Clear();

			preview = Bake(slice, rows);
			Cache[key] = preview;
			return preview;
		}

		/// <summary>
		/// Destroys every cached preview.
		/// </summary>
		public static void Clear()
		{
			foreach (var preview in Cache.Values)
			{
				if (preview != null)
					Object.DestroyImmediate(preview);
			}

			Cache.Clear();
		}

		[InitializeOnLoadMethod]
		private static void Register()
		{
			AssemblyReloadEvents.beforeAssemblyReload -= Clear;
			AssemblyReloadEvents.beforeAssemblyReload += Clear;
		}

		private static Texture2D Bake(in PointLightChordSlice slice, int rows)
		{
			var columns = PointLightChordTable.ColumnsFor(rows);
			NativeArray<float> curve = default;
			NativeArray<float> gradientCurve = default;
			NativeArray<half2> gradient = default;
			if (slice.Source == LightProfileSource.Curve)
			{
				curve = new NativeArray<float>(LightProfile.CurveSamples, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
				slice.Profile.SampleRadialProfile(curve.AsSpan());
			}

			var table = PointLightChordTable.BakeData(rows, columns, slice.Model, Allocator.TempJob, curve);
			if (slice.Colored)
			{
				gradientCurve = new NativeArray<float>(LightProfile.CurveSamples, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
				slice.SampleGradientCurve(gradientCurve.AsSpan());
				gradient = PointLightChordTable.BakeData(rows, columns, slice.Model, Allocator.TempJob, gradientCurve);
			}

			try
			{
				var core = slice.Colored ? (Vector4)slice.Profile.CoreColor.linear : Vector4.one;
				var edge = slice.Colored ? (Vector4)slice.Profile.EdgeColor.linear : Vector4.one;
				var colors = new float3[table.Length];
				var brightest = 0f;
				for (var i = 0; i < table.Length; i++)
				{
					var chord = (float)table[i].x;
					var weighted = gradient.IsCreated ? (float)gradient[i].x : chord;
					var color = ((float4)core).xyz * chord + ((float4)edge - (float4)core).xyz * weighted;
					colors[i] = math.max(color, 0f);
					brightest = math.max(brightest, math.cmax(colors[i]));
				}

				var scale = brightest > 0f ? 1f / brightest : 0f;
				var pixels = new Color32[table.Length];
				for (var i = 0; i < table.Length; i++)
				{
					var tone = math.round(255f * math.sqrt(math.saturate(colors[i] * scale)));
					pixels[i] = new Color32((byte)tone.x, (byte)tone.y, (byte)tone.z, 255);
				}

				var texture = new Texture2D(columns, rows, TextureFormat.RGBA32, false, true)
				{
					name = "Fuluma Light Profile Preview",
					hideFlags = HideFlags.HideAndDontSave,
					filterMode = FilterMode.Bilinear,
					wrapMode = TextureWrapMode.Clamp
				};
				texture.SetPixels32(pixels);
				texture.Apply(false, false);
				return texture;
			}
			finally
			{
				table.Dispose();
				if (gradient.IsCreated)
					gradient.Dispose();
				if (curve.IsCreated)
					curve.Dispose();
				if (gradientCurve.IsCreated)
					gradientCurve.Dispose();
			}
		}
	}
}
