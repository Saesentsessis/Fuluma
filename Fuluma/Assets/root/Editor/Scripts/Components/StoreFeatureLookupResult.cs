using System.Collections.Generic;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Editor.Core;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Components
{
	/// <summary>
	/// What the lookup found for one store. Lists hold renderer and quality level names, without duplicates.
	/// </summary>
	internal sealed class StoreFeatureLookupResult
	{
		/// <summary>Renderers with an active feature drawing the store.</summary>
		public readonly List<string> DrawingRenderers = new();

		/// <summary>Renderers whose feature for the store is disabled.</summary>
		public readonly List<string> DisabledRenderers = new();

		/// <summary>Renderers drawing the store with the feature's Clip Boxes fidelity feature off.</summary>
		public readonly List<string> NoClipBoxRenderers = new();

		/// <summary>Renderers drawing the store with the feature's Spot Light Profiles fidelity feature off.</summary>
		public readonly List<string> NoSpotProfileRenderers = new();

		/// <summary>Renderers drawing the store with Spot Light Profiles on but Spot Light Profile Colors off.</summary>
		public readonly List<string> NoSpotProfileColorRenderers = new();

		/// <summary>Renderers drawing the store with the feature's Point Light Profiles fidelity feature off.</summary>
		public readonly List<string> NoPointProfileRenderers = new();

		/// <summary>Renderers drawing the store with Point Light Profiles on but Point Light Profile Colors off.</summary>
		public readonly List<string> NoPointProfileColorRenderers = new();

		/// <summary>Quality levels whose pipeline draws the store on no renderer.</summary>
		public readonly List<string> MissingLevels = new();

		/// <summary>Whether any quality level renders with URP.</summary>
		public bool AnyUniversalPipeline;

		/// <summary>Number of quality levels.</summary>
		public int LevelCount;

		internal void Clear()
		{
			DrawingRenderers.Clear();
			DisabledRenderers.Clear();
			NoClipBoxRenderers.Clear();
			NoSpotProfileRenderers.Clear();
			NoSpotProfileColorRenderers.Clear();
			NoPointProfileRenderers.Clear();
			NoPointProfileColorRenderers.Clear();
			MissingLevels.Clear();
			AnyUniversalPipeline = false;
			LevelCount = 0;
		}
	}
}
