using Saesentsessis.Fuluma.Rendering.Proxy;
using UnityEditor;

namespace Saesentsessis.Fuluma.Editor.Proxy
{
	/// <summary>
	/// Inspector of a <see cref="PointLightProxyArrayDescriptor"/>: see <see cref="ProxyArrayDescriptorEditor"/>.
	/// </summary>
	[CustomEditor(typeof(PointLightProxyArrayDescriptor))]
	internal sealed class PointLightProxyArrayDescriptorEditor : ProxyArrayDescriptorEditor
	{
		/// <inheritdoc/>
		protected override int MaxLodCount => PointLightProxyArrayDescriptor.MaxLodCount;
	}
}
