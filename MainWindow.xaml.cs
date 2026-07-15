using NAudio.CoreAudioApi;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using System.Windows.Threading;
using GoogleCast;
using VinylRouter.CaptureHelpers;
using VinylRouter.Casting;
using VinylRouter.Data;
using VinylRouter.Tagging;

namespace VinylRouter
{
	public partial class MainWindow : Window, INotifyPropertyChanged
	{
		private readonly MMDeviceEnumerator _mm = new();
		private readonly AudioEngine _engine = new();
		private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(33) }; // ~30 FPS

		// Device hot-plug: notifications arrive in bursts on COM threads,
		// so they restart this one-shot debounce on the UI thread.
		private readonly DispatcherTimer _deviceDebounce = new() { Interval = TimeSpan.FromMilliseconds(400) };
		private DeviceNotificationClient? _notifyClient;
		private readonly AppSettings _settings;

		private List<DeviceView> _inputViews = [];
		private List<OutputView> _outputViews = [];
		private List<IReceiver> _castReceivers = [];

		private Storyboard? vinylStoryboard;

		private TeeCaptureHelper? _tagCapture;
		private TagScheduler? _scheduler;

		private readonly CastService _cast = new();
		private readonly CastAudioServer _castServer = new();

		// ---- New: simple UI state + now playing fields
		public static readonly DependencyProperty IsPlayingProperty =
			DependencyProperty.Register(nameof(IsPlaying), typeof(bool), typeof(MainWindow),
				new PropertyMetadata(false, OnIsPlayingChanged));


		public event PropertyChangedEventHandler? PropertyChanged;
		private void OnPropertyChanged([CallerMemberName] string? name = null)
			=> PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

		private string _nowPlayingArtist = string.Empty;
		public string NowPlayingArtist
		{
			get => _nowPlayingArtist;
			set { if (_nowPlayingArtist != value) { _nowPlayingArtist = value; OnPropertyChanged(); } }
		}

		private string _nowPlayingSong = string.Empty;
		public string NowPlayingSong
		{
			get => _nowPlayingSong;
			set { if (_nowPlayingSong != value) { _nowPlayingSong = value; OnPropertyChanged(); } }
		}

		private string _shazamUrl = string.Empty;
		public string ShazamUrl
		{
			get => _shazamUrl;
			set { if (_shazamUrl != value) { _shazamUrl = value; OnPropertyChanged(); } }
		}

		private string _statusMessage = "Ready";
		public string StatusMessage
		{
			get => _statusMessage;
			set { if (_statusMessage != value) { _statusMessage = value; OnPropertyChanged(); } }
		}

		// Null (not empty string) when there's no art — Image/ImageBrush bindings
		// treat null as "draw nothing" but throw a converter error on "".
		private string? _coverArtUrl;
		public string? CoverArtUrl
		{
			get => _coverArtUrl;
			set { if (_coverArtUrl != value) { _coverArtUrl = value; OnPropertyChanged(); } }
		}

		private string _nowPlayingAlbumLine = string.Empty;
		public string NowPlayingAlbumLine
		{
			get => _nowPlayingAlbumLine;
			set { if (_nowPlayingAlbumLine != value) { _nowPlayingAlbumLine = value; OnPropertyChanged(); } }
		}

		public bool IsPlaying
		{
			get => (bool)GetValue(IsPlayingProperty);
			set => SetValue(IsPlayingProperty, value);
		}

		public MainWindow()
		{
			InitializeComponent();
			DataContext = this;

			_settings = AppSettings.Load();
			BufferSlider.Value = _settings.BufferMs;
			GainSlider.Value = _settings.Gain;

			LoadDevices();

			_deviceDebounce.Tick += (_, __) =>
			{
				_deviceDebounce.Stop();
				LoadDevices();
			};
			_notifyClient = new DeviceNotificationClient(() => Dispatcher.BeginInvoke(() =>
			{
				_deviceDebounce.Stop();
				_deviceDebounce.Start();
			}));
			_mm.RegisterEndpointNotificationCallback(_notifyClient);

			_uiTimer.Tick += (_, __) =>
			{
				PeakBar.Value = _engine.LastPeak;
				RmsBar.Value = _engine.LastRms;
			};

			Loaded += async (_, __) => await ScanForCastDevicesAsync();
		}

		private void LoadDevices()
		{
			// Keep whatever's currently selected across refreshes; fall back to
			// the saved selection from the last run on first load
			var prevIn = (InputCombo.SelectedItem as DeviceView)?.Id ?? _settings.InputDeviceId;
			var prevOut = (OutputCombo.SelectedItem as OutputView)?.Id ?? _settings.OutputDeviceId;

			var inputs = _mm.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
			var outputs = _mm.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();

			_inputViews = inputs.Select(d => new DeviceView { Id = d.ID, Name = d.FriendlyName, Device = d }).ToList();

			// Unified output list: local render devices first, Cast targets after
			_outputViews = outputs
				.Select(d => new OutputView { Id = d.ID, Name = d.FriendlyName, Device = d })
				.Concat(_castReceivers.Select(r => new OutputView
				{
					Id = "cast:" + r.FriendlyName,
					Name = r.FriendlyName + "  (Cast)",
					Cast = r,
				}))
				.ToList();

			InputCombo.ItemsSource = _inputViews;

			// Grouped view: "Direct devices" / "Network devices" section headers
			var outputView = new ListCollectionView(_outputViews);
			outputView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(OutputView.Category)));
			OutputCombo.ItemsSource = outputView;

			// GetDefaultAudioEndpoint throws when there are no devices of that flow
			string? defInId = null, defOutId = null;
			try { defInId = _mm.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).ID; } catch { }
			try { defOutId = _mm.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }

			InputCombo.SelectedItem =
				_inputViews.FirstOrDefault(v => v.Id == prevIn)
				?? _inputViews.FirstOrDefault(v => v.Name.Contains("USB", StringComparison.OrdinalIgnoreCase))
				?? _inputViews.FirstOrDefault(v => v.Id == defInId)
				?? _inputViews.FirstOrDefault();

			OutputCombo.SelectedItem =
				_outputViews.FirstOrDefault(v => v.Id == prevOut)
				?? _outputViews.FirstOrDefault(v => v.Id == defOutId)
				?? _outputViews.FirstOrDefault();
		}

		private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
		{
			LoadDevices();
			await ScanForCastDevicesAsync();
		}

		private async void StartBtn_Click(object sender, RoutedEventArgs e)
		{
			if (InputCombo.SelectedItem is not DeviceView inView ||
				OutputCombo.SelectedItem is not OutputView outView)
			{
				MessageBox.Show("Select input and output devices.");
				return;
			}

			var input = inView.Device;

			try
			{
				// 1) Start audio: local routing, or capture-only when the
				//    output is a Cast target (the cast stream is the output)
				_engine.Start(input, outView.Device, (int)BufferSlider.Value);

				if (outView.IsCast)
				{
					_castServer.Start(_engine.CaptureFormat!);
					var url = _castServer.GetUrlFor(outView.Cast!.IPEndPoint.Address);
					StatusMessage = $"Connecting to {outView.Cast.FriendlyName}…";
					await _cast.StartAsync(outView.Cast, url);
				}

				// 2) Tagging taps the same capture instead of opening the device again
				var tee = new TeeCaptureHelper(_engine.CaptureFormat!);
				tee.Start();                              // <-- sets SampleProvider
				_tagCapture = tee;

				_engine.DataTap = (buf, bytes) =>
				{
					tee.AddSamples(buf, 0, bytes);
					if (_castServer.IsRunning) _castServer.Write(buf, bytes);
				};
				_engine.OnCaptureStopped = ex => { if (ex != null) tee.Exception = ex; };

				// 3) Now build the scheduler with a started helper
				var opts = new TagSchedulerOptions { /* tweak if you want */ };
				_scheduler = new TagScheduler(_tagCapture, opts);

				// 4) Hook events → UI
				_scheduler.OnIdle += () => Dispatcher.Invoke(() =>
				{
					IsPlaying = false;
					StatusMessage = "Waiting for music…";
				});

				_scheduler.OnListening += () => Dispatcher.Invoke(() =>
				{
					IsPlaying = true;
					StatusMessage = "Listening…";
				});

				_scheduler.OnMatch += res => Dispatcher.Invoke(() =>
				{
					NowPlayingArtist = res.Artist ?? "Unknown Artist";
					NowPlayingSong = res.Title ?? "Unknown Track";
					ShazamUrl = string.IsNullOrWhiteSpace(res.Url) ? "https://www.shazam.com" : res.Url;
					CoverArtUrl = FirstNonEmpty(res.ArtworkUrl, res.CoverHqUrl, res.CoverUrl);
					NowPlayingAlbumLine = BuildAlbumLine(res);
					IsPlaying = true;
					StatusMessage = "Matched via Shazam";
				});

				_scheduler.OnError += msg => Dispatcher.Invoke(() => StatusMessage = msg);

				// 5) Go
				_scheduler.Start();

				// UI state
				StartBtn.IsEnabled = false;
				StopBtn.IsEnabled = true;
				StatusMessage = outView.IsCast ? $"Casting to {outView.Cast!.FriendlyName}" : "Routing…";
				FormatText.Text = outView.IsCast
					? $"In: {DescribeFormat(_engine.CaptureFormat)}  →  Cast: {outView.Cast!.FriendlyName}"
					: $"In: {DescribeFormat(_engine.CaptureFormat)}  →  Out: {DescribeFormat(_engine.RenderMixFormat)}";
				_uiTimer.Start();

				// A working combination is worth remembering even if the app
				// later exits uncleanly
				SaveSettings();
			}
			catch (Exception ex)
			{
				// Tear down whatever partially started so Start can be retried cleanly
				StopEverything();
				MessageBox.Show("Failed to start audio: " + ex.Message);
			}
		}


		private void StopBtn_Click(object sender, RoutedEventArgs e)
		{
			StopEverything();
			StatusMessage = "Stopped";
		}

		private void GainSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
		{
			_engine.Gain = (float)e.NewValue;
		}

		// ---- Custom title bar ----
		private void MinBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
		private void MaxBtn_Click(object sender, RoutedEventArgs e)
			=> WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
		private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

		// ---- Google Cast ----

		private async Task ScanForCastDevicesAsync()
		{
			RefreshBtn.IsEnabled = false;
			var previous = StatusMessage;
			StatusMessage = "Scanning for Cast devices…";
			try
			{
				_castReceivers = (await _cast.DiscoverAsync()).ToList();
				LoadDevices();     // rebuilds the output list, preserving selection
				StatusMessage = _castReceivers.Count == 0
					? "No Cast devices found"
					: $"Found {_castReceivers.Count} Cast device(s) / group(s)";
			}
			catch (Exception ex)
			{
				StatusMessage = "Cast scan failed: " + ex.Message;
			}
			finally
			{
				RefreshBtn.IsEnabled = true;
				if (StartBtn.IsEnabled == false)  // routing active: restore its status
					StatusMessage = previous;
			}
		}

		private async Task StopCastAsync()
		{
			try { await _cast.StopAsync(); } catch { }
			_castServer.Stop();
		}

		private void StopEverything()
		{
			// Casting streams the live capture, so it can't outlive routing
			if (_cast.IsCasting || _castServer.IsRunning)
				_ = StopCastAsync();

			_uiTimer.Stop();
			_scheduler?.Stop();
			_scheduler = null;

			// Detach the tap before tearing anything down so no capture
			// callback lands on a disposed helper
			_engine.DataTap = null;
			_engine.OnCaptureStopped = null;

			_tagCapture?.Dispose();
			_tagCapture = null;

			_engine.Stop();

			StartBtn.IsEnabled = true;
			StopBtn.IsEnabled = false;
			FormatText.Text = string.Empty;
			IsPlaying = false;
			CoverArtUrl = null;
			NowPlayingAlbumLine = string.Empty;
		}

		private static string? FirstNonEmpty(params string?[] values) =>
			values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

		private static string BuildAlbumLine(ShazamResult res)
		{
			var parts = new List<string>(3);
			if (!string.IsNullOrWhiteSpace(res.AlbumName)) parts.Add(res.AlbumName);
			if (res.AlbumYear is { Length: >= 4 }) parts.Add(res.AlbumYear[..4]);
			if (!string.IsNullOrWhiteSpace(res.Genre)) parts.Add(res.Genre);
			return string.Join("  •  ", parts);
		}

		private static string DescribeFormat(NAudio.Wave.WaveFormat? f) =>
			f is null
				? "—"
				: $"{f.SampleRate / 1000.0:0.#} kHz {f.BitsPerSample}-bit {(f.Channels switch { 1 => "mono", 2 => "stereo", var c => c + " ch" })}";

		protected override void OnClosed(EventArgs e)
		{
			if (_notifyClient != null)
				try { _mm.UnregisterEndpointNotificationCallback(_notifyClient); } catch { }

			SaveSettings();

			_ = _cast.StopAsync();   // best effort on the way out
			_castServer.Dispose();

			_scheduler?.Stop();
			_tagCapture?.Dispose();
			_engine.Dispose();
			base.OnClosed(e);
		}

		private void SaveSettings()
		{
			_settings.InputDeviceId = (InputCombo.SelectedItem as DeviceView)?.Id ?? _settings.InputDeviceId;
			_settings.OutputDeviceId = (OutputCombo.SelectedItem as OutputView)?.Id ?? _settings.OutputDeviceId;
			_settings.BufferMs = BufferSlider.Value;
			_settings.Gain = GainSlider.Value;
			_settings.Save();
		}

		// COM callbacks arrive on arbitrary threads — keep them trivial and
		// hop to the dispatcher via the injected action
		private sealed class DeviceNotificationClient : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
		{
			private readonly Action _devicesChanged;
			public DeviceNotificationClient(Action devicesChanged) => _devicesChanged = devicesChanged;

			public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _devicesChanged();
			public void OnDeviceAdded(string pwstrDeviceId) => _devicesChanged();
			public void OnDeviceRemoved(string deviceId) => _devicesChanged();
			public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { }
			public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
		}

		// ---- New: handle hyperlink to Shazam (from Now Playing card)
		private void Hyperlink_RequestNavigate(object? sender, RequestNavigateEventArgs e)
		{
			try
			{
				Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
			}
			catch
			{
				// swallow; not critical
			}
			e.Handled = true;
		}

		// ---- New: DP change hook for play/pause visibility & spin behavior
		private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
		{
			var win = (MainWindow)d;
			var playing = (bool)e.NewValue;

			var sb = win.vinylStoryboard ?? (Storyboard)win.FindResource("SpinStory");
			win.vinylStoryboard = sb;

			// Always stop any current animation first
			sb?.Stop(win);

			if (playing && sb is not null && sb.Children.Count > 0)
			{
				// Make sure the animation points at the "playing" disc's RotateTransform
				Storyboard.SetTargetName(sb.Children[0], "RecordRotate_Playing");
				sb.Begin(win, true);
			}
		}

	}
}
