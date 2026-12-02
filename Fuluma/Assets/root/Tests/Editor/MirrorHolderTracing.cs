using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Buffers;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Turns on <see cref="LightGpuMirror.TraceHoldersForTests"/> for the whole test assembly, so a test that finds a GPU
	/// mirror held by more passes than expected can name where those passes were created (test 66 failed intermittently
	/// on 2026-12-01/02 with six extra holders on the default store's mirror; cause not found yet).
	/// </summary>
	[SetUpFixture]
	public class MirrorHolderTracing
	{
		[OneTimeSetUp]
		public void TraceHolders() => LightGpuMirror.TraceHoldersForTests = true;

		[OneTimeTearDown]
		public void StopTracing() => LightGpuMirror.TraceHoldersForTests = false;
	}
}
