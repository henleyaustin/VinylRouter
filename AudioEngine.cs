using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VinylRouter
{
	public sealed class AudioEngine : IDisposable
    {
        private WasapiCapture? _capture;
        private WasapiOut? _render;
        private IWaveProvider? _pipe;
        private BufferedWaveProvider? _buffer;
        private MediaFoundationResampler? _resampler;

        // Applied in-place in the capture callback, so playback, meters, and
        // the tag tap all see the boosted signal. Read on the capture thread.
        private volatile float _gain = 1f;
        public float Gain
        {
            get => _gain;
            set => _gain = Math.Clamp(value, 0.1f, 10f);
        }

        public float LastPeak { get; private set; }
        public float LastRms  { get; private set; }
        public WaveFormat? CaptureFormat { get; private set; }
        public WaveFormat? RenderMixFormat { get; private set; }

        // Second consumer of the same capture (the tagger). Invoked on the
        // capture thread with NAudio's reused buffer — consume synchronously.
        public Action<byte[], int>? DataTap { get; set; }

        // Fires when the capture stops; non-null exception means it died
        // (e.g. device unplugged) rather than a normal Stop().
        public Action<Exception?>? OnCaptureStopped { get; set; }

        /// Pass output = null for capture-only mode (e.g. when the audio is
        /// consumed via DataTap for casting instead of a local device).
        public void Start(MMDevice input, MMDevice? output, int bufferMs)
        {
            Stop();

            _capture = new WasapiCapture(input, false, bufferMs);

            CaptureFormat = _capture.WaveFormat;
            RenderMixFormat = null;

            if (output != null)
            {
                // Small cap so capture/render clock drift can't accumulate seconds of
                // latency (default BufferDuration is 5s). Overflow drops a chunk and
                // resnaps latency instead of drifting.
                _buffer = new BufferedWaveProvider(_capture.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromMilliseconds(Math.Max(500, bufferMs * 4))
                };

                _render = new WasapiOut(output,
                    AudioClientShareMode.Shared,
                    false, bufferMs);

                RenderMixFormat = output.AudioClient.MixFormat;
                _pipe = EnsureFormat(_buffer, RenderMixFormat!);
                _render.Init(_pipe);
            }

            _capture.DataAvailable += (s, e) =>
            {
                ApplyGain(e.Buffer, e.BytesRecorded, _capture!.WaveFormat);
                _buffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
                ComputeMeters(e.Buffer, e.BytesRecorded, _capture!.WaveFormat);
                DataTap?.Invoke(e.Buffer, e.BytesRecorded);
            };

            _capture.RecordingStopped += (s, e) => OnCaptureStopped?.Invoke(e.Exception);

            _capture.StartRecording();
            _render?.Play();
        }

        private IWaveProvider EnsureFormat(IWaveProvider source, WaveFormat target)
        {
            if (FormatsMatch(source.WaveFormat, target))
                return source;

            _resampler = new MediaFoundationResampler(source, target)
            {
                ResamplerQuality = 60
            };
            return _resampler;
        }

        private static bool FormatsMatch(WaveFormat a, WaveFormat b) =>
            a.SampleRate == b.SampleRate && a.Channels == b.Channels && a.Encoding == b.Encoding && a.BitsPerSample == b.BitsPerSample;

        private void ApplyGain(byte[] buf, int bytes, WaveFormat fmt)
        {
            var g = _gain;
            if (Math.Abs(g - 1f) < 0.001f) return;

            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
            {
                for (int i = 0; i + 4 <= bytes; i += 4)
                {
                    var s = Math.Clamp(BitConverter.ToSingle(buf, i) * g, -1f, 1f);
                    BitConverter.TryWriteBytes(buf.AsSpan(i, 4), s);
                }
            }
            else if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16)
            {
                for (int i = 0; i + 2 <= bytes; i += 2)
                {
                    var s = (short)Math.Clamp((int)(BitConverter.ToInt16(buf, i) * g), short.MinValue, short.MaxValue);
                    BitConverter.TryWriteBytes(buf.AsSpan(i, 2), s);
                }
            }
            // other formats: pass through untouched
        }

        private void ComputeMeters(byte[] buf, int bytes, WaveFormat fmt)
        {
            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
            {
                int samples = bytes / 4;
                float peak = 0f;
                double sum = 0d;
                for (int i = 0; i < samples; i++)
                {
                    float s = BitConverter.ToSingle(buf, i * 4);
                    float a = Math.Abs(s);
                    if (a > peak) peak = a;
                    sum += s * s;
                }
                LastPeak = Math.Clamp(peak, 0, 1);
                LastRms = (float)Math.Sqrt(sum / Math.Max(1, samples));
                return;
            }

            if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16)
            {
                int samples = bytes / 2;
                int peak = 0;
                double sum = 0d;
                for (int i = 0; i < samples; i++)
                {
                    short s = BitConverter.ToInt16(buf, i * 2);
                    int a = Math.Abs(s);
                    if (a > peak) peak = a;
                    double nf = s / 32768.0;
                    sum += nf * nf;
                }
                LastPeak = Math.Clamp(peak / 32768f, 0, 1);
                LastRms  = (float)Math.Sqrt(sum / Math.Max(1, samples));
                return;
            }

            // Fallback: don’t crash, just zero out.
            LastPeak = 0; LastRms = 0;
        }

        public void Stop()
        {
            try { _render?.Stop(); } catch { /* ignore */ }
            try { _capture?.StopRecording(); } catch { /* ignore */ }

            _resampler?.Dispose(); _resampler = null;
            _render?.Dispose(); _render = null;
            _capture?.Dispose(); _capture = null;

            _pipe = null; _buffer = null;
        }

        public void Dispose() => Stop();
    }
}
