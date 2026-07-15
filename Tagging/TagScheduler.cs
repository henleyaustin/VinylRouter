using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VinylRouter.CaptureHelpers;
using VinylRouter.Data;

namespace VinylRouter.Tagging
{
	public sealed class TagSchedulerOptions
	{
		public float SignalThreshold { get; init; } = 0.015f; // ~ -36 dBFS
		public int ArmMs { get; init; } = 500;
		public int QuietGapTriggerMs { get; init; } = 2000;
		public int MinSampleMs { get; init; } = 3200;
		public int MaxExtraMs { get; init; } = 2000;

		// rate limiting
		public int BucketCapacity { get; init; } = 3;                  // burst
		public TimeSpan BucketRefill { get; init; } = TimeSpan.FromMinutes(1); // ~3/min
		public TimeSpan MinInterval { get; init; } = TimeSpan.FromSeconds(15);
		public TimeSpan PostSuccessMin { get; init; } = TimeSpan.FromSeconds(60);
		public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(2);
	}

	public sealed class TagScheduler : IDisposable
	{
		private readonly ICaptureHelper _helper;
		private readonly TagSchedulerOptions _opt;
		private readonly Random _rng = new();

		// simple token bucket
		private double _tokens;
		private DateTime _lastRefill;

		private CancellationTokenSource? _cts;
		private Task? _runner;
		private string? _lastId;

		public event Action? OnIdle;        // silence / nothing happening
		public event Action? OnListening;   // signal but no match yet
		public event Action<ShazamResult>? OnMatch;       // new match
		public event Action<string>? OnError;       // textual error

		public TagScheduler(ICaptureHelper helper, TagSchedulerOptions? opt = null)
		{
			_helper = helper ?? throw new ArgumentNullException(nameof(helper));
			_opt = opt ?? new TagSchedulerOptions();
			_tokens = _opt.BucketCapacity;
			_lastRefill = DateTime.UtcNow;
		}

		public void Start()
		{
			if (_runner != null) return;
			if (_helper.SampleProvider == null)
				throw new InvalidOperationException("Capture helper not started. Call helper.Start() before TagScheduler.Start().");

			_cts = new CancellationTokenSource();
			_runner = Task.Run(() => LoopAsync(_cts.Token));
		}

		public void Stop()
		{
			try { _cts?.Cancel(); } catch { }
			_runner = null;
		}

		public void Dispose() => Stop();

		private async Task LoopAsync(CancellationToken ct)
		{
			var nextAllowed = DateTime.UtcNow;
			var backoff = _opt.MinInterval;
			bool idleNotified = false;

			while (!ct.IsCancellationRequested)
			{
				// 1) Wait until signal is stable, draining the provider meanwhile.
				//    Returns false after QuietGapTriggerMs of continuous silence.
				bool gotSignal = await WaitForStableLevelAsync(_helper.SampleProvider!, _opt.SignalThreshold, _opt.ArmMs, _opt.QuietGapTriggerMs, ct);
				if (!gotSignal)
				{
					if (ct.IsCancellationRequested) break;

					if (!idleNotified)
					{
						OnIdle?.Invoke();
						idleNotified = true;
					}
					continue;
				}
				idleNotified = false;

				// 2) Scheduling: rate limit + “right before track end” targeting
				await RespectScheduleAsync(nextAllowed, ct);
				while (!ConsumeToken())
				{
					var delay = EstimatedRefillDelay();
					await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(250), ct);
				}

				// 3) Single attempt
				ShazamResult? res = null;
				try
				{
					res = await CaptureAndTag.RunSingleAttemptAsync(_helper, _opt.MinSampleMs, _opt.MaxExtraMs);
				}
				catch (OperationCanceledException) { break; }
				catch (Exception ex)
				{
					OnError?.Invoke("Tag error: " + ex.Message);
					backoff = Clamp(backoff * 1.5, _opt.MinInterval, _opt.MaxBackoff);
					nextAllowed = DateTime.UtcNow + backoff + Jitter(300);
					continue;
				}

				var retryMs = Math.Max(0, res?.RetryMs ?? 0);

				if (res?.Success == true && !string.IsNullOrEmpty(res.ID))
				{
					if (!string.Equals(res.ID, _lastId, StringComparison.Ordinal))
					{
						_lastId = res.ID;
						OnMatch?.Invoke(res);
					}

					// schedule near next boundary (or relax)
					nextAllowed = DateTime.UtcNow + NextScanDelayFrom(res) + Jitter(400);
					backoff = _opt.PostSuccessMin;
				}
				else
				{
					// no match but we have signal; tell UI we're listening
					OnListening?.Invoke();

					// honor server retry if present, else adaptive backoff
					var wait = retryMs > 0
						? TimeSpan.FromMilliseconds(retryMs)
						: backoff;

					nextAllowed = DateTime.UtcNow + wait + Jitter(300);
					if (retryMs == 0)
						backoff = Clamp(backoff * 1.3, _opt.MinInterval, _opt.MaxBackoff);
				}
			}
		}

		// ---------- helpers ----------

		private async Task<bool> WaitForStableLevelAsync(NAudio.Wave.ISampleProvider sp, float threshold, int holdMs, int quietTimeoutMs, CancellationToken ct)
		{
			const int stepMs = 50;
			int need = holdMs;
			int quietMs = 0;
			var chunk = Math.Max(1, sp.WaveFormat.SampleRate * stepMs / 1000);
			var buf = new float[chunk];

			while (!ct.IsCancellationRequested && need > 0)
			{
				var read = sp.Read(buf, 0, buf.Length);             // drains buffer
				float sum = 0; for (int i = 0; i < read; i++) sum += buf[i] * buf[i];
				var rms = read > 0 ? MathF.Sqrt(sum / read) : 0f;

				if (rms >= threshold)
				{
					need -= stepMs;
					quietMs = 0;
				}
				else
				{
					need = holdMs;
					quietMs += stepMs;
					if (quietMs >= quietTimeoutMs)
						return false;
				}

				await Task.Delay(stepMs, ct);
			}
			return !ct.IsCancellationRequested;
		}

		private async Task RespectScheduleAsync(DateTime nextAllowed, CancellationToken ct)
		{
			var now = DateTime.UtcNow;
			if (now < nextAllowed)
				await Task.Delay(nextAllowed - now, ct);
		}

		private bool ConsumeToken()
		{
			RefillTokens();
			if (_tokens >= 1.0) { _tokens -= 1.0; return true; }
			return false;
		}

		private void RefillTokens()
		{
			var now = DateTime.UtcNow;
			var delta = (now - _lastRefill).TotalSeconds;
			_lastRefill = now;

			var perSec = _opt.BucketCapacity / _opt.BucketRefill.TotalSeconds;
			_tokens = Math.Min(_opt.BucketCapacity, _tokens + delta * perSec);
		}

		private TimeSpan EstimatedRefillDelay()
		{
			var perSec = _opt.BucketCapacity / _opt.BucketRefill.TotalSeconds;
			var deficit = 1.0 - _tokens;
			if (deficit <= 0) return TimeSpan.Zero;
			return TimeSpan.FromSeconds(deficit / perSec);
		}

		private TimeSpan NextScanDelayFrom(ShazamResult r)
		{
			// schedule slightly before the song ends
			var duration = Math.Max(0, r.DurationSec);
			var effOffset = Math.Max(0, r.MatchOffsetSec + (double.IsFinite(r.TimeSkewSec) ? r.TimeSkewSec : 0));
			var remaining = Math.Max(0, duration - effOffset);

			var cushion = TimeSpan.FromSeconds(Math.Clamp(remaining * 0.08, 6, 12));
			var delay = TimeSpan.FromSeconds(Math.Clamp(remaining - cushion.TotalSeconds, 20, 90));
			return delay;
		}

		private TimeSpan Jitter(int ms) => TimeSpan.FromMilliseconds(_rng.Next(0, ms));
		private static TimeSpan Clamp(TimeSpan val, TimeSpan min, TimeSpan max)
			=> val < min ? min : (val > max ? max : val);
	}
}
