using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// GPU cost of clipped lights by clip class: 64 overlapping spot lights or 64 point lights, each with no box, one keep
	/// box, three boxes (the general class with an empty slot) or four boxes, through structured or constant buffers. Runs
	/// only with <c>FULUMA_BENCHMARK</c> set.
	/// </summary>
	public class ClipBoxGpuBenchmarks
	{
		private const string BenchmarkVariable = "FULUMA_BENCHMARK";

		private static void IgnoreUnlessBenchmarking()
		{
			if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(BenchmarkVariable)))
				Assert.Ignore($"Set {BenchmarkVariable}=1 to run the benchmark.");
		}

		/// <summary>
		/// Milliseconds per frame the lights add (with minus without), once per run, sorted.
		/// </summary>
		private static List<double> MeasureLightCost(RenderScene scene, int frames = 40, int runs = 7)
		{
			var samples = new List<double>(runs);
			for (var run = 0; run < runs; run++)
			{
				var empty = scene.TimeFrames(frames, withLights: false);
				var lit = scene.TimeFrames(frames, withLights: true);
				samples.Add(lit - empty);
			}

			samples.Sort();
			return samples;
		}

		private static ClipBoxReference[] Boxes(RenderScene scene, int count)
		{
			// A room, an annex (second keep) and up to two pillars (subtracts): one box is the one-box class, three and four
			// the general class (three leaves slot 3 empty).
			var placements = new[]
			{
				(Matrix4x4.TRS(new Vector3(0f, 0f, 4f), Quaternion.identity, new Vector3(9f, 7f, 8f)), ClipBoxRole.Keep),
				(Matrix4x4.TRS(new Vector3(3f, 0f, 9f), Quaternion.Euler(0f, 20f, 0f), new Vector3(4f, 7f, 4f)), ClipBoxRole.Keep),
				(Matrix4x4.TRS(new Vector3(-1f, 0f, 4f), Quaternion.identity, new Vector3(0.8f, 8f, 0.8f)), ClipBoxRole.Subtract),
				(Matrix4x4.TRS(new Vector3(1.5f, 0f, 6f), Quaternion.identity, new Vector3(0.8f, 8f, 0.8f)), ClipBoxRole.Subtract)
			};

			var references = new ClipBoxReference[count];
			for (var i = 0; i < count; i++)
				references[i] = new ClipBoxReference(scene.AddClipBox(placements[i].Item1, ClipBoxData.Default), placements[i].Item2);

			return references;
		}

		[Test]
		public void Benchmark_ClipClasses([Values(0, 1, 3, 4)] int boxCount,
			[Values(GpuBufferType.PreferStructured, GpuBufferType.Constant)] GpuBufferType bufferType,
			[Values(true, false)] bool spotLights)
		{
			IgnoreUnlessBenchmarking();

			using var scene = new RenderScene(size: 1024);
			scene.SetCamera(new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 6f), 70f);
			scene.UseGpuBufferType(bufferType);

			var boxes = Boxes(scene, boxCount);
			var spot = RenderScene.DefaultTestLight();
			spot.InnerAngleDegrees = 30f;
			spot.OuterAngleDegrees = 60f;
			var point = RenderScene.DefaultTestPointLight();

			var random = new System.Random(1234);
			for (var i = 0; i < 64; i++)
			{
				var position = new Vector3((float)random.NextDouble() * 8f - 4f, (float)random.NextDouble() * 6f - 3f, (float)random.NextDouble() * 6f - 2f);
				var direction = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() + 0.2f);
				var pointPosition = new Vector3((float)random.NextDouble() * 8f - 4f, (float)random.NextDouble() * 6f - 3f, (float)random.NextDouble() * 6f);
				if (spotLights)
					scene.AddLight(position, Quaternion.LookRotation(direction), spot, boxes);
				else
					scene.AddPointLight(pointPosition, point, boxes);
			}

			var samples = MeasureLightCost(scene);
			var median = samples[samples.Count / 2];
			TestContext.WriteLine($"BENCHMARK clip boxes {boxCount}, {bufferType}, 64 {(spotLights ? "spot" : "point")} lights @1024x1024 on {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType}): " +
			                      $"median {median:F3} ms/frame for the lights, runs [{string.Join(", ", samples.Select(x => x.ToString("F3")))}]");
		}
	}
}
