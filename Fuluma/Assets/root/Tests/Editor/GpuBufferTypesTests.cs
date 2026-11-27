using System.Text.RegularExpressions;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="GpuBufferTypes.Resolve(GpuBufferType, in GpuCapabilities)"/> on made-up devices, and the feature's
	/// <see cref="FulumaRenderFeature.ActiveGpuBufferType"/> on this one.
	/// </summary>
	public class GpuBufferTypesTests
	{
		// ---------- Helpers ----------

		private static GpuCapabilities Device(GraphicsDeviceType api = GraphicsDeviceType.Direct3D12, bool instancing = true,
			int vertexStructuredBuffers = 8, bool constant = true, int maxConstantBufferSize = 65536, int alignment = 256)
			=> new(api, instancing, vertexStructuredBuffers > 0, vertexStructuredBuffers, constant, maxConstantBufferSize, alignment);

		// The 15C on OpenGL ES (Mali-G52: no vertex structured buffers) and on Vulkan, the S4 (Adreno 320: no instancing,
		// no constant buffers), a desktop on D3D12 and on OpenGL Core.
		private static readonly GpuCapabilities MaliGles = Device(GraphicsDeviceType.OpenGLES3, vertexStructuredBuffers: 0, alignment: 16);
		private static readonly GpuCapabilities MaliVulkan = Device(GraphicsDeviceType.Vulkan, alignment: 16);
		private static readonly GpuCapabilities Adreno320 = Device(GraphicsDeviceType.OpenGLES3, instancing: false,
			vertexStructuredBuffers: 0, constant: false, maxConstantBufferSize: 0, alignment: 16);
		private static readonly GpuCapabilities Desktop = Device();
		private static readonly GpuCapabilities DesktopGl = Device(GraphicsDeviceType.OpenGLCore);

		private static GpuBufferStorage Resolve(GpuBufferType type, in GpuCapabilities device)
			=> GpuBufferTypes.Resolve(type, device, constantPathExists: true);

		// ---------- Tests ----------

		[Test]
		public void Auto_FollowsUrpsPlatformRule()
		{
			Assert.AreEqual(GpuBufferStorage.Structured, Resolve(GpuBufferType.Auto, Desktop));
			Assert.AreEqual(GpuBufferStorage.Structured, Resolve(GpuBufferType.Auto, MaliVulkan));
			Assert.AreEqual(GpuBufferStorage.Constant, Resolve(GpuBufferType.Auto, DesktopGl), "OpenGL Core prefers constant buffers.");
			Assert.AreEqual(GpuBufferStorage.Constant, Resolve(GpuBufferType.Auto, MaliGles));
		}

		[Test]
		public void EachTypeFallsBackOnlyDownTheList()
		{
			var noStructured = Device(vertexStructuredBuffers: 0);
			var noConstant = Device(GraphicsDeviceType.OpenGLES3, constant: false);

			Assert.AreEqual(GpuBufferStorage.Constant, Resolve(GpuBufferType.PreferStructured, noStructured));
			Assert.AreEqual(GpuBufferStorage.Structured, Resolve(GpuBufferType.PreferStructured, DesktopGl));
			Assert.AreEqual(GpuBufferStorage.Structured, Resolve(GpuBufferType.Auto, noConstant), "Auto falls back to structured buffers.");
			Assert.AreEqual(GpuBufferStorage.Constant, Resolve(GpuBufferType.Constant, Desktop));
			Assert.AreEqual(GpuBufferStorage.None, Resolve(GpuBufferType.Constant, noConstant), "Constant has nothing below it.");
		}

		[Test]
		public void NeedsInstancing_AndEnoughOfEachBuffer()
		{
			Assert.AreEqual(GpuBufferStorage.None, Resolve(GpuBufferType.Auto, Adreno320));
			Assert.AreEqual(GpuBufferStorage.None, Resolve(GpuBufferType.PreferStructured, Device(instancing: false)));

			var fewStructured = Device(vertexStructuredBuffers: GpuBufferTypes.StructuredBuffersNeeded - 1, constant: false);
			Assert.AreEqual(GpuBufferStorage.None, Resolve(GpuBufferType.PreferStructured, fewStructured));

			var smallConstant = Device(vertexStructuredBuffers: 0, maxConstantBufferSize: GpuBufferTypes.ConstantWindowBytes - 16);
			Assert.AreEqual(GpuBufferStorage.None, Resolve(GpuBufferType.Constant, smallConstant));

			var noOffsets = Device(vertexStructuredBuffers: 0, alignment: 0);
			Assert.AreEqual(GpuBufferStorage.None, Resolve(GpuBufferType.Constant, noOffsets), "Windows need offset binding.");
		}

		[Test]
		public void WithoutTheConstantPath_ConstantBuffersCountAsUnsupported()
		{
			Assert.AreEqual(GpuBufferStorage.Structured, GpuBufferTypes.Resolve(GpuBufferType.Auto, DesktopGl, constantPathExists: false));
			Assert.AreEqual(GpuBufferStorage.None, GpuBufferTypes.Resolve(GpuBufferType.Auto, MaliGles, constantPathExists: false));
			Assert.AreEqual(GpuBufferStorage.None, GpuBufferTypes.Resolve(GpuBufferType.Constant, Desktop, constantPathExists: false));
		}

		[Test]
		public void Feature_ActiveGpuBufferType_IsWhatThisDeviceResolvesTo(
			[Values(GpuBufferType.Auto, GpuBufferType.PreferStructured, GpuBufferType.Constant)] GpuBufferType type)
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();

			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			try
			{
				Assert.AreEqual(GpuBufferType.Auto, feature.GpuBufferType, "Auto is the default.");
				var expected = GpuBufferTypes.Resolve(type, GpuCapabilities.Current);
				if (expected == GpuBufferStorage.None)
					LogAssert.Expect(LogType.Error, new Regex("could not be initialized"));

				feature.Create();
				feature.GpuBufferType = type;

				Assert.AreEqual(expected, feature.ActiveGpuBufferType);
				Assert.AreEqual(expected != GpuBufferStorage.None, feature.SpotLightRenderPass.IsCreated);
			}
			finally
			{
				feature.Dispose();
				Object.DestroyImmediate(feature);
			}
		}
	}
}
