using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Tests.Editor.Utils
{
	/// <summary>
	/// A point light as the point reference reads it (white, intensity 1).
	/// </summary>
	internal readonly struct BruteForcePointLight
	{
		public readonly float3 Position;
		public readonly double Range;

		/// <summary>
		/// Henyey-Greenstein's g; 0: isotropic.
		/// </summary>
		public readonly double Anisotropy;

		public readonly bool UnityFalloff;
		public readonly bool PointLamp;

		public BruteForcePointLight(float3 position, double range, double anisotropy, bool unityFalloff, bool pointLamp)
		{
			Position = position;
			Range = range;
			Anisotropy = anisotropy;
			UnityFalloff = unityFalloff;
			PointLamp = pointLamp;
		}
	}
}
