using System;
using System.Reflection;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Collections.LowLevel.Unsafe;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="FulumaRenderFeatureSettings"/> compares its values as memory, which is only right without padding.
	/// </summary>
	public class FulumaRenderFeatureSettingsTests
	{
		/// <summary>
		/// The bytes of <paramref name="type"/>'s fields, nested value blocks summed field by field.
		/// </summary>
		private static int FieldBytes(Type type)
		{
			var bytes = 0;
			foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
			{
				var fieldType = field.FieldType;
				bytes += fieldType.IsPrimitive || fieldType.IsEnum ? UnsafeUtility.SizeOf(fieldType) : FieldBytes(fieldType);
			}

			return bytes;
		}

		/// <summary>
		/// Every value block is exactly its fields (no padding inside, so <see cref="FulumaRenderFeatureSettings.Same{T}"/>
		/// compares only values), and the values add up to a multiple of 8 bytes (no padding after them next to the
		/// settings' 8-byte references).
		/// <para>Guards a field of another size added to a block: its padding would hold arbitrary bytes and make equal
		/// settings compare different.</para>
		/// </summary>
		[TestCase(typeof(FulumaRenderFeatureShape))]
		[TestCase(typeof(FulumaRenderFeatureScattering))]
		[TestCase(typeof(FulumaRenderFeatureValues))]
		public void ValueBlocks_HaveNoPadding(Type block)
		{
			Assert.AreEqual(FieldBytes(block), UnsafeUtility.SizeOf(block), $"{block.Name} has padding.");
			if (block == typeof(FulumaRenderFeatureValues))
				Assert.AreEqual(0, UnsafeUtility.SizeOf(block) % 8, "The values end where an 8-byte reference could follow.");
		}

		/// <summary>
		/// The default settings (no passes built yet) need a rebuild against any captured settings, and settings equal in
		/// every value need none.
		/// </summary>
		[Test]
		public void NeedsRebuild_FromTheDefault_Always_AndBetweenEqualSettings_Never()
		{
			var captured = new FulumaRenderFeatureSettings
			{
				Values = new FulumaRenderFeatureValues { Shape = new FulumaRenderFeatureShape { Captured = 1 } }
			};

			Assert.IsTrue(FulumaRenderFeatureSettings.NeedsRebuild(default, captured));
			Assert.IsFalse(FulumaRenderFeatureSettings.NeedsRebuild(captured, captured));
		}
	}
}
