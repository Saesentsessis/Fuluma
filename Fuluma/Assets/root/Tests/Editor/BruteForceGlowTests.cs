using NUnit.Framework;
using Saesentsessis.Fuluma.Tests.Editor.Utils;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="BruteForceGlow"/>: the render tests' brute-force references run in Burst jobs for speed, but the
	/// specification is the same functions run in Mono.
	/// </summary>
	public class BruteForceGlowTests
	{
		/// <summary>
		/// The Burst jobs give what Mono gives on a fixed set of rays (spot and point lights, every light model, clip
		/// regions, rays from outside, inside and missing). Guards against the fast references drifting from the
		/// specification: a Burst float mode that reorders the sums, or a math function Burst computes differently, would
		/// quietly move every brute-force comparison. The comparisons also run this check once before their first batch.
		/// </summary>
		[Test]
		public void Burst_MatchesManaged()
		{
			TestContext.WriteLine(BruteForceGlow.VerifyBurstMatchesManaged());
		}
	}
}
