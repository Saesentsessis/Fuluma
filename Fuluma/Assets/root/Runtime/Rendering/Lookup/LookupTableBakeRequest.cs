using System.Collections.Generic;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// How one consumer wants a table baked.
	/// </summary>
	internal struct LookupTableBakeRequest
	{
		public LookupTable Table;
		public LookupTableBaking Baking;
		public ComputeShader Compute;
		public Shader RasterShader;
		public LookupTableStrategy Strategy;
	}
}
