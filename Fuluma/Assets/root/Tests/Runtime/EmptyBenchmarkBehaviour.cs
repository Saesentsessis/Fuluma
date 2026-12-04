using UnityEngine;

namespace Saesentsessis.Fuluma.Tests
{
	/// <summary>
	/// A component with empty <c>OnEnable</c> / <c>OnDisable</c>: what toggling a component costs Unity itself, the floor
	/// under the fake light components' enable and disable (the Editor tests' enable/disable benchmark). In the runtime
	/// test assembly: Unity attaches no MonoBehaviour from an Editor assembly.
	/// </summary>
	[ExecuteAlways, AddComponentMenu("")]
	public sealed class EmptyBenchmarkBehaviour : MonoBehaviour
	{
		private void OnEnable()
		{
		}

		private void OnDisable()
		{
		}
	}
}
