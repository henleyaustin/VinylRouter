using GoogleCast;
using GoogleCast.Channels;
using GoogleCast.Models.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace VinylRouter.Casting
{
	/// Thin wrapper over the GoogleCast library: discover devices/groups,
	/// launch the default media receiver, point it at our live stream.
	sealed class CastService
	{
		private Sender? _sender;

		public IReceiver? ConnectedReceiver { get; private set; }
		public bool IsCasting => _sender != null;

		public async Task<IReadOnlyList<IReceiver>> DiscoverAsync()
			=> (await new DeviceLocator().FindReceiversAsync()).ToList();

		public async Task StartAsync(IReceiver receiver, string streamUrl)
		{
			await StopAsync();

			var sender = new Sender();
			await sender.ConnectAsync(receiver);

			var media = sender.GetChannel<IMediaChannel>();
			await sender.LaunchAsync(media);

			await media.LoadAsync(new MediaInformation
			{
				ContentId = streamUrl,
				ContentType = "audio/wav",
				StreamType = StreamType.Live,
				Metadata = new GenericMediaMetadata
				{
					Title = "Vinyl Router",
					Subtitle = "Live from turntable",
				},
			});

			_sender = sender;
			ConnectedReceiver = receiver;
		}

		public async Task StopAsync()
		{
			var sender = _sender;
			_sender = null;
			ConnectedReceiver = null;
			if (sender == null) return;

			try { await sender.GetChannel<IReceiverChannel>().StopAsync(); } catch { }
			try { sender.Disconnect(); } catch { }
		}
	}
}
