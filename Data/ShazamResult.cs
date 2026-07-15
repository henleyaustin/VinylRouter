namespace VinylRouter.Data
{
	public class ShazamResult
	{
		public bool Success { get; set; }
		public string ID { get; set; } = "";
		public string Title { get; set; } = "";
		public string Artist { get; set; } = "";
		public string Url { get; set; } = "";
		public string AppleSongID { get; set; } = "";

		// NEW:
		public string CoverUrl { get; set; } = "";
		public string CoverHqUrl { get; set; } = "";
		public string ArtworkUrl { get; set; } = "";
		public string ArtworkTextColor1 { get; set; } = ""; // hex rgb
		public string ArtworkBgColor { get; set; } = "";

		public string Genre { get; set; } = "";
		public string Label { get; set; } = "";
		public string Isrc { get; set; } = "";
		public bool Explicit { get; set; }

		public string AlbumName { get; set; } = "";
		public string AlbumYear { get; set; } = "";

		public string PreviewUrl { get; set; } = "";

		public double MatchOffsetSec { get; set; }
		public double DurationSec { get; set; }
		public double TimeSkewSec { get; set; }

		public string[]? Lyrics { get; set; }
		public int RetryMs { get; set; }
	}
}
