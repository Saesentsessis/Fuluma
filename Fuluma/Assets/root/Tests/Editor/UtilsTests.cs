using System;
using NUnit.Framework;
using Saesentsessis.Fuluma.Utils;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The package's small utilities (<c>Runtime/Utils</c>). No graphics device needed.
	/// </summary>
	public class UtilsTests
	{
		/// <summary>
		/// <c>FormatUtils</c> writes byte counts for the inspectors' memory readouts ("CPU 1.50 KB, GPU 96 B"): whole
		/// bytes below 1024, then two decimals (cut, not rounded) in binary units, picked with bit tricks. Checked at
		/// every unit boundary, on both sides, up to <c>long.MaxValue</c>; the span version must write the same text, and
		/// refuse a span that is one character short instead of writing past it.
		/// <para>Guards a wrong readout next to the buffer-size settings (people size their buffers by it), and the
		/// span version overrunning its buffer.</para>
		/// </summary>
		[TestCase(0L, "0 B")]
		[TestCase(1L, "1 B")]
		[TestCase(9L, "9 B")]
		[TestCase(10L, "10 B")]
		[TestCase(999L, "999 B")]
		[TestCase(1000L, "1000 B")]
		[TestCase(1023L, "1023 B")]
		[TestCase(1024L, "1.00 KB")]
		[TestCase(1025L, "1.00 KB")]
		[TestCase(1034L, "1.00 KB")]
		[TestCase(1035L, "1.01 KB")]
		[TestCase(1536L, "1.50 KB")]
		[TestCase(1048575L, "1023.99 KB")]
		[TestCase(1048576L, "1.00 MB")]
		[TestCase(1572864L, "1.50 MB")]
		[TestCase(1073741823L, "1023.99 MB")]
		[TestCase(1073741824L, "1.00 GB")]
		[TestCase(1099511627776L, "1.00 TB")]
		[TestCase(1125899906842624L, "1.00 PB")]
		[TestCase(1152921504606846976L, "1.00 EB")]
		[TestCase(long.MaxValue, "7.99 EB")]
		public void FormatByteSize_AtEveryUnitBoundary(long bytes, string expected)
		{
			Assert.AreEqual(expected, FormatUtils.FormatByteSize(bytes));

			// The span version: the same text with room to spare and with exactly enough room.
			Span<char> roomy = stackalloc char[32];
			Assert.IsTrue(FormatUtils.TryFormatByteSize(roomy, bytes, out var written));
			Assert.AreEqual(expected, roomy.Slice(0, written).ToString());

			Span<char> exact = stackalloc char[expected.Length];
			Assert.IsTrue(FormatUtils.TryFormatByteSize(exact, bytes, out written));
			Assert.AreEqual(expected.Length, written);
			Assert.AreEqual(expected, exact.ToString());

			// One character short: refused, nothing reported as written, the guard character behind the span untouched.
			Span<char> guarded = stackalloc char[expected.Length];
			guarded.Fill('#');
			var tooShort = guarded.Slice(0, expected.Length - 1);
			Assert.IsFalse(FormatUtils.TryFormatByteSize(tooShort, bytes, out written));
			Assert.AreEqual(0, written);
			Assert.AreEqual('#', guarded[expected.Length - 1], "The character behind a span that is too short.");
		}

		/// <summary>
		/// A negative byte count is an error, not a number to format: the string version says so, the span version
		/// refuses.
		/// <para>Guards an overflowed size showing up as a plausible readout.</para>
		/// </summary>
		[Test]
		public void FormatByteSize_Negative_IsAnError()
		{
			StringAssert.Contains("ERROR", FormatUtils.FormatByteSize(-1));
			StringAssert.Contains("ERROR", FormatUtils.FormatByteSize(long.MinValue));

			Span<char> span = stackalloc char[32];
			Assert.IsFalse(FormatUtils.TryFormatByteSize(span, -1, out var written));
			Assert.AreEqual(0, written);
		}

		/// <summary>
		/// A light's color goes to the GPU as the raw bytes of its <see cref="Color32"/>: red in the lowest byte, alpha in
		/// the highest, which is the order the shader decodes (<c>FulumaDecodeRGBA8</c>) and the order
		/// <c>Emits</c> masks by (alpha = top byte). <c>WithFullBrightness</c> scales a color so its largest channel is 1
		/// (gizmo colors), keeping hue and alpha; black becomes white.
		/// <para>Guards swapped channels (a red light drawn blue, or alpha taken for a color channel when deciding
		/// whether a light emits), and gizmos of dim lights drawn black.</para>
		/// </summary>
		[Test]
		public void ColorUtils_PackRgbaInColor32ByteOrder_AndFullBrightnessKeepsTheHue()
		{
			Assert.AreEqual(0x04030201u, ColorUtils.ToPackedRGBA(new Color32(1, 2, 3, 4)));
			Assert.AreEqual(0xFF0000FFu, ColorUtils.ToPackedRGBA(new Color32(255, 0, 0, 255)), "Red is the lowest byte, alpha the highest.");
			Assert.AreEqual(0x00FFFFFFu, ColorUtils.ToPackedRGBA(new Color32(255, 255, 255, 0)));

			foreach (var color in new[] { new Color32(1, 2, 3, 4), new Color32(255, 128, 0, 77), new Color32(0, 0, 0, 0), new Color32(255, 255, 255, 255) })
			{
				var back = ColorUtils.FromPackedRGBA(ColorUtils.ToPackedRGBA(color));
				Assert.IsTrue(back.r == color.r && back.g == color.g && back.b == color.b && back.a == color.a, $"{color} round trip gave {back}.");
			}

			var bright = ColorUtils.WithFullBrightness(new Color(0.2f, 0.1f, 0.05f, 0.3f));
			Assert.AreEqual(1f, bright.r, 1e-6f);
			Assert.AreEqual(0.5f, bright.g, 1e-6f);
			Assert.AreEqual(0.25f, bright.b, 1e-6f);
			Assert.AreEqual(0.3f, bright.a, 1e-6f, "Alpha is kept.");

			var hdr = ColorUtils.WithFullBrightness(new Color(4f, 2f, 0f, 1f));
			Assert.AreEqual(1f, hdr.r, 1e-6f, "Colors above 1 come down to 1.");
			Assert.AreEqual(0.5f, hdr.g, 1e-6f);

			var black = ColorUtils.WithFullBrightness(new Color(0f, 0f, 0f, 0.5f));
			Assert.AreEqual(new Color(1f, 1f, 1f, 0.5f), black, "Black has no hue: white.");
		}
	}
}
