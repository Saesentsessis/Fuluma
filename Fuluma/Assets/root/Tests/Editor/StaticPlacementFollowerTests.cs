using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Editor.Components;
using Saesentsessis.Fuluma.Rendering.Components;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="StaticPlacementFollower"/>: outside play mode, static fake lights and clip boxes follow Transform edits
	/// made through the Undo system (what the Scene view tools and the Inspector do), and undo and redo.
	/// <para>Guards the reported gap (2026-12-02): moving a static light in the Scene view left its glow where it was,
	/// though the docs said Editor edits apply by themselves.</para>
	/// </summary>
	public class StaticPlacementFollowerTests
	{
		private readonly List<Object> _created = new();
		private LightStore _store;

		[SetUp]
		public void SetUp() => _store = Track(ScriptableObject.CreateInstance<LightStore>());

		[TearDown]
		public void TearDown()
		{
			for (var i = _created.Count - 1; i >= 0; i--)
			{
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);
			}

			_created.Clear();
		}

		/// <summary>
		/// A recorded move of a static point light, of the parent of a static spot light and of a static clip box reaches
		/// the store; a dynamic light's placement is its Transform's anyway.
		/// </summary>
		[Test]
		public void RecordedMoves_ReachTheStore_ForStaticLightsAndBoxes()
		{
			var point = Create<FakePointLight>("Point");
			var parent = Track(new GameObject("Fuluma Test Parent")).transform;
			var spot = Create<FakeSpotLight>("Spot");
			spot.transform.SetParent(parent, false);
			var box = Create<FakeLightClipBox>("Box");

			Move(point.transform, new Vector3(3f, 0f, 0f));
			Move(parent, new Vector3(0f, 4f, 0f));
			Move(box.transform, new Vector3(0f, 0f, 5f));
			StaticPlacementFollower.Flush();

			Assert.AreEqual(3f, _store.GetPointLightTransforms(LightTransformMode.Static)[0].Position.x, 1e-4f, "The point light.");
			Assert.AreEqual(4f, _store.GetSpotLightTransforms(LightTransformMode.Static)[0].Position.y, 1e-4f,
				"The spot light under the moved parent.");

			Assert.IsTrue(box.TryGetRegistration(out _, out var handle));
			var packed = _store.GetClipBoxes()[handle.Slot.Index];
			Assert.Less(math.length(packed.ToBox(new float3(0f, 0f, 5f))), 1e-4f, "The box centre is at its new position.");
		}

		/// <summary>
		/// Undo moves a static light back, and the store follows.
		/// </summary>
		[Test]
		public void Undo_MovesTheStaticLightBack()
		{
			var point = Create<FakePointLight>("Point");
			Move(point.transform, new Vector3(2f, 0f, 0f));
			StaticPlacementFollower.Flush();

			Undo.PerformUndo();
			StaticPlacementFollower.Flush();

			Assert.AreEqual(0f, point.transform.position.x, 1e-4f, "Undo should have moved the Transform back.");
			Assert.AreEqual(0f, _store.GetPointLightTransforms(LightTransformMode.Static)[0].Position.x, 1e-4f);
		}

		// ---------- Helpers ----------

		/// <summary>
		/// Moves <paramref name="transform"/> the way the editor tools do: recorded with Undo, then flushed.
		/// </summary>
		private static void Move(Transform transform, Vector3 position)
		{
			Undo.RecordObject(transform, "Fuluma Test Move");
			transform.position = position;
			Undo.FlushUndoRecordObjects();
		}

		/// <summary>
		/// An active static component of type <typeparamref name="T"/> on the test store, at the origin.
		/// </summary>
		private T Create<T>(string name) where T : Component
		{
			var go = Track(new GameObject($"Fuluma Test {name}"));
			go.SetActive(false);
			var component = go.AddComponent<T>();

			switch (component)
			{
				case FakeLightComponent light:
					light.OverrideStore = _store;
					break;
				case FakeLightClipBox box:
					box.OverrideStore = _store;
					break;
			}

			go.SetActive(true);
			return component;
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}
