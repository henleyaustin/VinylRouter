using NAudio.CoreAudioApi;

namespace VinylRouter.Data
{
	public sealed class DeviceView
	{
		public required string Id { get; init; }
		public required string Name { get; init; }
		public required MMDevice Device { get; init; }

		// The custom ComboBox template renders the selection box via
		// ToString, so make it show the friendly name
		public override string ToString() => Name;
	}
}
