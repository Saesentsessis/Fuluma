using Saesentsessis.Fuluma.Rendering.URP;

namespace Saesentsessis.Fuluma.Editor.Build
{
	/// <summary>
	/// A <see cref="FulumaRenderFeature"/> a build uses (<see cref="FulumaShaderStrippingSource.CollectFeatures"/>) and the
	/// name logs and reports give it: its renderer's asset path, then the feature's name.
	/// </summary>
	internal readonly struct UsedFeature
	{
		public readonly FulumaRenderFeature Feature;
		public readonly string Name;

		public UsedFeature(FulumaRenderFeature feature, string name)
		{
			Feature = feature;
			Name = name;
		}
	}
}
