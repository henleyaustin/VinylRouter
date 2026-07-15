// Adapted from shazam-for-real by Aleksey Martynov (ISC license)
// https://github.com/AlekseyMartynov/shazam-for-real — see THIRD-PARTY-NOTICES.md

using VinylRouter.CaptureHelpers;
using VinylRouter.Data;

namespace VinylRouter.Tagging
{
	static class CaptureAndTag
	{
		private static readonly float[] CHUNK = new float[Analysis.CHUNK_SIZE];

		/// Build sig from ~minSampleMs of audio and POST once.
		public static async Task<ShazamResult?> RunSingleAttemptAsync(
			ICaptureHelper captureHelper, int minSampleMs = 3000, int maxExtraMs = 2500)
		{
			var analysis = new Analysis();
			var finder = new PeakFinder(analysis);
			var tagId = Guid.NewGuid().ToString();

			var targetMs = Math.Max(1000, minSampleMs);
			var hardStopMs = targetMs + Math.Max(0, maxExtraMs);

			while (true)
			{
				var rc = await ReadChunkAsync(captureHelper);
				if (rc == ReadChunkResult.EOF) return null;
				if (rc == ReadChunkResult.SampleProviderChanged)
				{
					analysis = new Analysis();
					finder = new PeakFinder(analysis);
					continue;
				}

				analysis.AddChunk(CHUNK);

				if (analysis.ProcessedMs >= targetMs || analysis.ProcessedMs >= hardStopMs)
					break;
			}

			var sigBytes = Sig.Write(Analysis.SAMPLE_RATE, analysis.ProcessedSamples, finder);
			return await ShazamService.SendRequestAsync(tagId, analysis.ProcessedMs, sigBytes);
		}

		private static async Task<ReadChunkResult> ReadChunkAsync(ICaptureHelper helper)
		{
			var sp = helper.SampleProvider
				?? throw new InvalidOperationException("Capture helper not started.");
			var offset = 0; var remaining = CHUNK.Length;

			while (true)
			{
				if (helper.Exception != null)
					System.Runtime.ExceptionServices.ExceptionDispatchInfo
						.Capture(helper.Exception).Throw();

				if (!ReferenceEquals(helper.SampleProvider, sp))
					return ReadChunkResult.SampleProviderChanged;

				var read = sp.Read(CHUNK, offset, remaining);
				if (read == remaining) return ReadChunkResult.OK;
				if (!helper.Live) return ReadChunkResult.EOF;

				offset += read;
				remaining -= read;
				await Task.Delay(30).ConfigureAwait(false);
			}
		}

		private enum ReadChunkResult { OK, SampleProviderChanged, EOF }
	}
}
