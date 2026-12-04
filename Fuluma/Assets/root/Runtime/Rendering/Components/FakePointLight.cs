using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Components
{
	/// <summary>
	/// A fake volumetric point light: a glowing sphere around this <see cref="Transform"/>'s position, drawn by the Fuluma
	/// renderer feature. It needs no Unity <see cref="Light"/>; to mirror an existing one, use <see cref="LinkedFakeLight"/>
	/// instead.
	/// </summary>
	/// <remarks>
	/// Static by default (see <see cref="FakeLightComponent.SyncTransform"/>): call
	/// <see cref="FakeLightComponent.ApplyTransform"/> after moving it, and <see cref="FakeLightComponent.ApplyData"/>
	/// (or set <see cref="Data"/>) after changing its parameters from code. Only the position matters: a point light has
	/// no orientation, and the Transform's scale doesn't change its range.
	/// </remarks>
	[ExecuteAlways, DisallowMultipleComponent, AddComponentMenu("Light/Volumetric/Fake Point Light")]
	public class FakePointLight : FakeLightComponent
	{
		[Tooltip("Color, intensity and range of the light.")]
		[SerializeField] private PointLightData data = PointLightData.Default;

		/// <summary>
		/// Light parameters. Setting the property pushes them to the store immediately.
		/// </summary>
		public PointLightData Data
		{
			get => data;
			set
			{
				data = value;
				ApplyData();
			}
		}

		/// <inheritdoc/>
		protected override LightHandle Register(LightStore store, LightTransformMode mode)
		{
			var handle = mode == LightTransformMode.Dynamic
				? store.AddPointLight(transform, data)
				: store.AddPointLight(transform.position, data);

			return handle;
		}

		/// <inheritdoc/>
		protected override void UpdateData(LightStore store, in LightHandle handle)
		{
			store.SetPointLight(handle, data);
		}

		/// <inheritdoc/>
		protected override void UpdateTransform(LightStore store, in LightHandle handle)
		{
			store.SetPointLightPosition(handle, transform.position);
		}
	}
}
