using Saesentsessis.Fuluma.Rendering.Proxy;
using UnityEditor;

namespace Saesentsessis.Fuluma.Editor.Proxy
{
	/// <summary>
	/// Inspector of a <see cref="SpotLightProxyArrayDescriptor"/>: see <see cref="ProxyArrayDescriptorEditor"/>.
	/// </summary>
	[CustomEditor(typeof(SpotLightProxyArrayDescriptor))]
	internal sealed class SpotLightProxyArrayDescriptorEditor : ProxyArrayDescriptorEditor
	{
		/// <inheritdoc/>
		protected override int MaxLodCount => SpotLightProxyArrayDescriptor.MaxLodCount;
	}
}
