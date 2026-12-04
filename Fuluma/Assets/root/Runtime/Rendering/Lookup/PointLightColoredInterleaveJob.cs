using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// A colored table slice's CPU bake, last step: the chord integrals (<see cref="Chord"/>) and the Blend-weighted ones
	/// (<see cref="Gradient"/>), baked apart, into the RGBA16F texels (<see cref="Values"/>: two half2 per texel, chord
	/// first).
	/// </summary>
	[BurstCompile]
	internal struct PointLightColoredInterleaveJob : IJobParallelForBatch
	{
		[ReadOnly] public NativeArray<half2> Chord;
		[ReadOnly] public NativeArray<half2> Gradient;
		[WriteOnly, NativeDisableParallelForRestriction] public NativeArray<half2> Values;

		public void Execute(int start, int count)
		{
			for (var i = start; i < start + count; i++)
			{
				Values[2 * i] = Chord[i];
				Values[2 * i + 1] = Gradient[i];
			}
		}
	}
}
