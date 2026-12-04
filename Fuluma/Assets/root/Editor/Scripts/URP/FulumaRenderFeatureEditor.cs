using Saesentsessis.Fuluma.Editor.Drawing;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEditor;

namespace Saesentsessis.Fuluma.Editor.URP
{
	/// <summary>
	/// <see cref="FulumaRenderFeature"/>'s Inspector: the pass event, then the feature's settings in foldable sections
	/// (<see cref="SectionedEditor"/>; Lights starts open, the others folded).
	/// </summary>
	[CustomEditor(typeof(FulumaRenderFeature))]
	internal sealed class FulumaRenderFeatureEditor : SectionedEditor
	{
	}
}
