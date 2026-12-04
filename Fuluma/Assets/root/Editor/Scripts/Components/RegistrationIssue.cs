using System.Collections.Generic;
using System.Text;
using Saesentsessis.Fuluma.Core;
using UnityEditor;
using UnityEngine;

namespace Saesentsessis.Fuluma.Editor.Components
{
	/// <summary>
	/// Why a component isn't registered, and how serious that is.
	/// </summary>
	internal readonly struct RegistrationIssue
	{
		public readonly string Text;
		public readonly MessageType Type;

		public RegistrationIssue(string text, MessageType type)
		{
			Text = text;
			Type = type;
		}
	}
}
