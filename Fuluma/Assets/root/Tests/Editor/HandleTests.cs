using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The public handle and reference value types: equality, hashing and memory layout. No graphics device needed.
	/// </summary>
	public class HandleTests
	{
		private readonly List<Object> _created = new();
		private LightStore _store;
		private LightStore _otherStore;

		[SetUp]
		public void SetUp()
		{
			_store = Track(ScriptableObject.CreateInstance<LightStore>());
			_otherStore = Track(ScriptableObject.CreateInstance<LightStore>());
		}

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
		/// Handles are values users keep in fields, lists and dictionaries: two handles are equal exactly when they name
		/// the same light of the same store allocation (slot, version, epoch, type and pool), equal handles hash alike,
		/// and the null handle equals <c>default</c>. Checked over lights of every kind in two stores, so slots, types,
		/// pools and epochs each differ somewhere while the rest coincides; the same for clip box handles and references.
		/// <para>Guards a dictionary keyed by handles mixing up lights (a field left out of <c>Equals</c> or
		/// <c>GetHashCode</c>): the first spot light and the first point light of a store share slot, version and
		/// epoch.</para>
		/// </summary>
		[Test]
		public void Handles_EqualityAndHash_SeparateTypeModeEpochAndSlot()
		{
			var spot = new SpotLightData { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = 1f, OuterAngleDegrees = 30f };
			var point = new PointLightData { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = 1f };
			var placement = new Placement { Rotation = Quaternion.identity };

			var lights = new List<LightHandle> { LightHandle.Null };
			foreach (var store in new[] { _store, _otherStore })
			{
				// Two of each kind: the first of each kind shares slot and version with the first of every other kind.
				for (var i = 0; i < 2; i++)
				{
					lights.Add(store.AddSpotLight(placement, spot));
					lights.Add(store.AddSpotLight(NewTransform(), spot));
					lights.Add(store.AddPointLight(float3.zero, point));
					lights.Add(store.AddPointLight(NewTransform(), point));
				}
			}

			Assert.IsTrue(default(LightHandle) == LightHandle.Null);
			Assert.AreEqual(default(LightHandle).GetHashCode(), LightHandle.Null.GetHashCode());

			var byHandle = new Dictionary<LightHandle, int>();
			for (var i = 0; i < lights.Count; i++)
			{
				var copy = lights[i];
				Assert.IsTrue(lights[i] == copy && lights[i].Equals(copy) && lights[i].Equals((object)copy), $"Handle {i} equals its copy.");
				Assert.IsFalse(lights[i] != copy);
				Assert.AreEqual(lights[i].GetHashCode(), copy.GetHashCode(), $"Handle {i}: equal handles hash alike.");
				Assert.AreEqual(i == 0, lights[i].IsNull, $"Handle {i}: only the null handle is null.");

				for (var j = 0; j < lights.Count; j++)
				{
					if (i == j)
						continue;

					Assert.IsFalse(lights[i] == lights[j], $"Handles {i} and {j} name different lights.");
					Assert.IsTrue(lights[i] != lights[j]);
					Assert.IsFalse(lights[i].Equals((object)lights[j]));
				}

				byHandle.Add(lights[i], i);
			}

			for (var i = 0; i < lights.Count; i++)
				Assert.AreEqual(i, byHandle[lights[i]], "A handle finds its own entry.");

			Assert.IsFalse(lights[1].Equals("not a handle"));

			// Clip box handles and references.
			var boxes = new List<ClipBoxHandle> { ClipBoxHandle.Null };
			foreach (var store in new[] { _store, _otherStore })
			{
				boxes.Add(store.AddClipBox(placement, ClipBoxData.Default));
				boxes.Add(store.AddClipBox(NewTransform(), ClipBoxData.Default));
			}

			Assert.IsTrue(default(ClipBoxHandle) == ClipBoxHandle.Null);
			var references = new HashSet<ClipBoxReference>();
			for (var i = 0; i < boxes.Count; i++)
			{
				var copy = boxes[i];
				Assert.IsTrue(boxes[i] == copy && boxes[i].Equals((object)copy));
				Assert.AreEqual(boxes[i].GetHashCode(), copy.GetHashCode());
				Assert.AreEqual(i == 0, boxes[i].IsNull);

				for (var j = 0; j < boxes.Count; j++)
				{
					if (i != j)
						Assert.IsTrue(boxes[i] != boxes[j], $"Box handles {i} and {j} name different boxes.");
				}

				Assert.IsTrue(references.Add(ClipBoxReference.Keep(boxes[i])));
				Assert.IsTrue(references.Add(ClipBoxReference.Subtract(boxes[i])), "The role is part of a reference's identity.");
				Assert.IsFalse(references.Add(new ClipBoxReference(boxes[i], ClipBoxRole.Keep)), "Equal references are one set entry.");
				Assert.AreEqual(ClipBoxReference.Keep(boxes[i]).GetHashCode(), new ClipBoxReference(boxes[i], ClipBoxRole.Keep).GetHashCode());
			}
		}

		/// <summary>
		/// <see cref="ClipBoxReference"/> packs a box handle and its role into 16 bytes with an explicit layout: the role
		/// sits at byte 13, right behind the handle's last field. That only works while the handle's fields end at byte
		/// 13 (the slot handle comes from another package). The role must lie outside every field of the handle, and for
		/// every pool and role a reference must give back the handle and role it was made from.
		/// <para>Guards a layout change in the slot handle (a package update) making the role overwrite the handle's
		/// pool, or the reverse: a Keep box read as Subtract, or a dynamic box's handle no longer valid.</para>
		/// </summary>
		[Test]
		public void ClipBoxReference_Layout_KeepsTheRoleClearOfTheHandle()
		{
			Assert.AreEqual(16, UnsafeUtility.SizeOf<ClipBoxReference>());

			var roleOffset = UnsafeUtility.GetFieldOffset(typeof(ClipBoxReference).GetField(nameof(ClipBoxReference.Role)));
			var handleOffset = UnsafeUtility.GetFieldOffset(typeof(ClipBoxReference).GetField(nameof(ClipBoxReference.Handle)));
			Assert.AreEqual(0, handleOffset);

			// The handle's fields, wherever they are: none may reach the role's byte.
			const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
			                                              | System.Reflection.BindingFlags.NonPublic;
			var handleEnd = 0;
			foreach (var field in typeof(ClipBoxHandle).GetFields(fields))
			{
				var end = UnsafeUtility.GetFieldOffset(field) + UnsafeUtility.SizeOf(field.FieldType);
				handleEnd = math.max(handleEnd, end);
			}

			Assert.Greater(handleEnd, 0, "The handle has fields.");
			Assert.LessOrEqual(handleEnd, roleOffset, $"The handle's fields end at byte {handleEnd}; the role is at byte {roleOffset}.");
			Assert.Less(roleOffset, UnsafeUtility.SizeOf<ClipBoxReference>());

			var placement = new Placement { Rotation = Quaternion.identity };
			var handles = new[]
			{
				ClipBoxHandle.Null,
				_store.AddClipBox(placement, ClipBoxData.Default),
				_store.AddClipBox(NewTransform(), ClipBoxData.Default),
				_store.AddClipBox(placement, ClipBoxData.Default),
				_store.AddClipBox(NewTransform(), ClipBoxData.Default)
			};

			foreach (var handle in handles)
			foreach (var role in new[] { ClipBoxRole.Keep, ClipBoxRole.Subtract })
			{
				var reference = new ClipBoxReference(handle, role);
				Assert.AreEqual(handle, reference.Handle, $"{handle.Mode} box as {role}: the handle.");
				Assert.AreEqual(handle.Mode, reference.Handle.Mode);
				Assert.AreEqual(role, reference.Role, $"{handle.Mode} box as {role}: the role.");
				Assert.AreEqual(handle.IsNull == false, _store.Contains(reference.Handle), "The handle from a reference is as valid as the original.");
			}

			Assert.AreEqual(ClipBoxReference.Keep(ClipBoxHandle.Null), default(ClipBoxReference), "The default reference keeps the null box.");
		}

		private Transform NewTransform()
			=> Track(new GameObject("Fuluma Test Transform") { hideFlags = HideFlags.HideAndDontSave }).transform;

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}
