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
	/// Small previews of point light chord table slices for the Inspector: a slice baked on the CPU at
	/// <see cref="Rows"/> x <see cref="Columns"/> (columns = the angle along the ray, left to right; rows = the distance
	/// from the lamp, bottom to top), normalized to its brightest value with a square-root tone so faint parts show. A
	/// Raw Table profile previews its own texture.
	/// </summary>
	/// <remarks>
	/// Cached per slice description (profile and its version, light model), so a preview bakes once per change.
	/// </remarks>
	internal static class LightProfilePreview
	{
		/// <summary>
		/// Preview rows; the columns follow the table's 2:1 shape.
		/// </summary>
		public const int Rows = 16;

		public static readonly int Columns = PointLightChordTable.ColumnsFor(Rows);

		/// <summary>
		/// Cached previews before the cache is emptied (old versions of edited profiles pile up otherwise).
		/// </summary>
		private const int MaxCached = 64;

		private static readonly Dictionary<PointLightChordSlice, Texture2D> Cache = new();

		[InitializeOnLoadMethod]
		private static void Register()
		{
			AssemblyReloadEvents.beforeAssemblyReload -= Clear;
			AssemblyReloadEvents.beforeAssemblyReload += Clear;
		}

		/// <summary>
		/// The preview of <paramref name="slice"/>: a Raw Table profile's texture, else a cached CPU bake.
		/// </summary>
		public static Texture2D Get(in PointLightChordSlice slice)
		{
			if (slice.Source == LightProfileSource.RawTable)
				return slice.Profile.RawTable;

			if (Cache.TryGetValue(slice, out var preview) && preview != null)
				return preview;

			if (Cache.Count >= MaxCached)
				Clear();

			preview = Bake(slice);
			Cache[slice] = preview;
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

		private static Texture2D Bake(in PointLightChordSlice slice)
		{
			NativeArray<float> curve = default;
			if (slice.Source == LightProfileSource.Curve)
			{
				curve = new NativeArray<float>(LightProfile.CurveSamples, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
				slice.Profile.SampleRadialProfile(curve.AsSpan());
			}

			var table = PointLightChordTable.BakeData(Rows, Columns, slice.Model, Allocator.TempJob, curve);

			try
			{
				var brightest = 0f;
				for (var i = 0; i < table.Length; i++)
					brightest = math.max(brightest, (float)table[i].x);

				var scale = brightest > 0f ? 1f / brightest : 0f;
				var pixels = new Color32[table.Length];
				for (var i = 0; i < table.Length; i++)
				{
					var value = (byte)math.round(255f * math.sqrt(math.saturate((float)table[i].x * scale)));
					pixels[i] = new Color32(value, value, value, 255);
				}

				var texture = new Texture2D(Columns, Rows, TextureFormat.RGBA32, false, true)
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
				if (curve.IsCreated)
					curve.Dispose();
			}
		}
	}
}
