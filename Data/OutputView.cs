using GoogleCast;
using NAudio.CoreAudioApi;

namespace VinylRouter.Data
{
	/// One entry in the unified Output list: either a local render device
	/// or a Google Cast device/group.
	public sealed class OutputView
	{
		public required string Name { get; init; }
		public required string Id { get; init; }
		public MMDevice? Device { get; init; }
		public IReceiver? Cast { get; init; }
		public bool IsCast => Cast != null;

		// Presentation for the grouped output picker (Segoe Fluent/MDL2 glyphs)
		public string Category => IsCast ? "Network devices" : "Direct devices";
		public string Sub => IsCast ? "Google Cast" : "WASAPI";
		public string Glyph => IsCast
			? "\uEC15"      // cast
			: Name.Contains("headphone", System.StringComparison.OrdinalIgnoreCase)
				? "\uE7F6"  // headphones
				: "\uE7F5"; // speaker
	}
}
