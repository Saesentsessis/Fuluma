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
	/// A spot light as the spot reference reads it: apex, unit axis and the packed light's range and angles, and the
	/// penumbra's shape: the angular profile <c>x^AngularPower</c> (2: the default, spot lights without a profile).
	/// </summary>
	internal readonly struct BruteForceSpotLight
	{
		public readonly float3 Apex;
		public readonly float3 Axis;
		public readonly float Range;
		public readonly float CosOuter;
		public readonly float AngleScale;
		public readonly float AngularPower;

		public BruteForceSpotLight(float3 apex, float3 axis, in SpotLightData data, float angularPower = 2f)
		{
			var packed = data.Pack();
			Apex = apex;
			Axis = axis;
			Range = packed.Range;
			CosOuter = packed.CosOuter;
			AngleScale = (float)packed.AngleScale;
			AngularPower = angularPower;
		}
	}
}
