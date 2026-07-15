using NAudio.Wave;
using System;

namespace VinylRouter.CaptureHelpers
{
	/// Tagging-side consumer of AudioEngine's single WASAPI capture.
	/// Fed via AddSamples from the engine's DataTap and resamples to the
	/// 16 kHz mono format the fingerprinter wants, so the input device is
	/// only ever opened once.
	class TeeCaptureHelper : ICaptureHelper
	{
		readonly BufferedWaveProvider _buf;
		readonly MediaFoundationResampler _resampler;

		public TeeCaptureHelper(WaveFormat sourceFormat)
		{
			_buf = new BufferedWaveProvider(sourceFormat)
			{
				ReadFully = false,
				DiscardOnBufferOverflow = true,
				BufferDuration = TimeSpan.FromSeconds(2),
			};

			_resampler = new MediaFoundationResampler(_buf, ICaptureHelper.WAVE_FORMAT)
			{
				ResamplerQuality = 60
			};
		}

		public bool Live => true;
		public ISampleProvider? SampleProvider { get; private set; }
		public Exception? Exception { get; set; }

		public void Start() => SampleProvider = _resampler.ToSampleProvider();

		// Called on the capture thread; BufferedWaveProvider is internally locked.
		public void AddSamples(byte[] buffer, int offset, int count)
			=> _buf.AddSamples(buffer, offset, count);

		public void Dispose() => _resampler.Dispose();
	}
}
