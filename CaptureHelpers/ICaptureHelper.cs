// Adapted from shazam-for-real by Aleksey Martynov (ISC license)
// https://github.com/AlekseyMartynov/shazam-for-real — see THIRD-PARTY-NOTICES.md

using NAudio.Wave;
using System;
using VinylRouter.Tagging;

namespace VinylRouter.CaptureHelpers
{
	public interface ICaptureHelper : IDisposable
	{
		static readonly WaveFormat WAVE_FORMAT = new(Analysis.SAMPLE_RATE, 16, 1);

		bool Live { get; }
		ISampleProvider? SampleProvider { get; }
		Exception? Exception { get; }

		void Start();
	}
}
