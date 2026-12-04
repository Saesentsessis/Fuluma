using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Random sequences of <see cref="LightStore"/> calls checked against a managed model after every step
	/// (<see cref="LightStoreFuzzer"/>). The store keeps four or five index-aligned lists per pool plus a
	/// <c>TransformAccessArray</c>, a box array with stable indices and per-light box references cleaned up lazily: one
	/// list left out of a swap-back, or one index mix-up, draws a light with another light's data, culls it by another
	/// light's sphere or clips it by another light's boxes. The existing store tests cover single hand-made cases of
	/// each. No graphics device needed.
	/// </summary>
	public class LightStoreFuzzTests
	{
		private const int Steps = 1500;

		private readonly List<Object> _created = new();
		private LightStore _store;

		[SetUp]
		public void SetUp()
		{
			_store = Track(ScriptableObject.CreateInstance<LightStore>());
		}

		[TearDown]
		public void TearDown()
		{
			// Destroying a store runs OnDisable, which releases its native memory.
			for (var i = _created.Count - 1; i >= 0; i--)
			{
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);
			}

			_created.Clear();
		}

		/// <summary>
		/// Adds, removes, changes, moves (one by one and in batches), clears and syncs spot and point lights of both pools
		/// in a seeded random order. After every step each live handle's packed transform, packed light, culling record,
		/// culling sphere and clip box references must be that light's own, every dynamic light must sit where its own
		/// <c>Transform</c> was at the last sync, and removed handles must stay dead. Guards the swap-back removal of
		/// every index-aligned list (a light drawn with another's data or culled by another's sphere).
		/// </summary>
		[TestCase(1)]
		[TestCase(20261201)]
		[TestCase(77)]
		public void Store_RandomOperations_KeepEveryArrayAlignedWithAModel(int seed) => Run(seed, LightStoreFuzzer.LightWeights);

		/// <summary>
		/// The same model with clip boxes as the subject: static and dynamic boxes are added, removed (their indices
		/// reused), reshaped, moved and synced while lights take and lose references to them. After every step each
		/// light must read exactly its own live boxes in order, each packed box must map its own corners, and each
		/// dynamic box must follow its own <c>Transform</c>. Guards the deferred reference cleanup, index reuse and the
		/// dynamic boxes' swap-back (a light clipped by a box it never had, or a box following another box's Transform).
		/// </summary>
		[TestCase(2)]
		[TestCase(20261202)]
		[TestCase(4242)]
		public void ClipBoxes_RandomOperations_MatchAModel(int seed) => Run(seed, LightStoreFuzzer.ClipBoxWeights);

		private void Run(int seed, (LightStoreFuzzer.Operation operation, int weight)[] weights)
		{
			var fuzzer = new LightStoreFuzzer(_store, seed, weights);
			var applied = new Dictionary<LightStoreFuzzer.Operation, int>();

			try
			{
				for (var step = 0; step < Steps; step++)
				{
					var operation = fuzzer.Step();
					applied[operation] = applied.GetValueOrDefault(operation) + 1;
					fuzzer.Verify();
				}

				TestContext.WriteLine($"seed {seed}: {Steps} steps over {applied.Count} kinds of operation; ended with " +
				                      $"{fuzzer.LightCount} lights and {fuzzer.LiveBoxCount()} boxes, {fuzzer.DeadLightHandleCount} dead " +
				                      $"light handles, {fuzzer.DeadBoxHandleCount} dead box handles");
				Assert.AreEqual(weights.Length, applied.Count, $"seed {seed}: every operation of the mix should have run.");
			}
			finally
			{
				// The store goes first: its TransformAccessArrays hold the fuzzer's Transforms.
				_store.Clear();
				fuzzer.Dispose();
			}
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}
