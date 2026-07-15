using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace VinylRouter.Casting
{
	/// Minimal HTTP server that streams the live capture as an endless
	/// 16-bit PCM WAV. Built on a raw TcpListener rather than HttpListener
	/// so no URL ACL / admin rights are needed. Supports multiple clients
	/// because the speakers in a Cast group may each fetch the stream.
	sealed class CastAudioServer : IDisposable
	{
		private const int PREFERRED_PORT = 5077;

		private TcpListener? _listener;
		private CancellationTokenSource? _cts;
		private WaveFormat? _sourceFormat;
		private readonly object _clientsLock = new();
		private readonly List<Channel<byte[]>> _clients = new();

		public int Port { get; private set; }
		public bool IsRunning => _listener != null;

		public void Start(WaveFormat sourceFormat)
		{
			Stop();

			bool supported =
				(sourceFormat.Encoding == WaveFormatEncoding.IeeeFloat && sourceFormat.BitsPerSample == 32) ||
				(sourceFormat.Encoding == WaveFormatEncoding.Pcm && sourceFormat.BitsPerSample == 16);
			if (!supported)
				throw new NotSupportedException("Unsupported capture format for casting: " + sourceFormat);

			_sourceFormat = sourceFormat;
			_cts = new CancellationTokenSource();

			try
			{
				_listener = new TcpListener(IPAddress.Any, PREFERRED_PORT);
				_listener.Start();
				Port = PREFERRED_PORT;
			}
			catch (SocketException)
			{
				// preferred port taken: fall back to an ephemeral one
				_listener = new TcpListener(IPAddress.Any, 0);
				_listener.Start();
				Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
			}

			_ = AcceptLoopAsync(_listener, _cts.Token);
		}

		/// Stream URL reachable from the given remote device — picks the local
		/// address Windows would route to it from (matters on multi-NIC boxes).
		public string GetUrlFor(IPAddress remote)
		{
			using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
			probe.Connect(remote, 65530);
			var local = ((IPEndPoint)probe.LocalEndPoint!).Address;
			return $"http://{local}:{Port}/stream.wav";
		}

		/// Called on the capture thread with raw capture bytes (post-gain).
		public void Write(byte[] buffer, int bytes)
		{
			var fmt = _sourceFormat;
			if (fmt == null) return;

			lock (_clientsLock)
			{
				if (_clients.Count == 0) return;
			}

			var pcm = ToPcm16(buffer, bytes, fmt);
			lock (_clientsLock)
			{
				foreach (var c in _clients)
					c.Writer.TryWrite(pcm);
			}
		}

		private static byte[] ToPcm16(byte[] buf, int bytes, WaveFormat fmt)
		{
			if (fmt.Encoding == WaveFormatEncoding.Pcm)
			{
				var copy = new byte[bytes];
				Array.Copy(buf, copy, bytes);
				return copy;
			}

			int samples = bytes / 4;
			var pcm = new byte[samples * 2];
			for (int i = 0; i < samples; i++)
			{
				float f = BitConverter.ToSingle(buf, i * 4);
				short s = (short)Math.Clamp((int)(f * 32767f), short.MinValue, short.MaxValue);
				pcm[i * 2] = (byte)s;
				pcm[i * 2 + 1] = (byte)(s >> 8);
			}
			return pcm;
		}

		private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
		{
			try
			{
				while (!ct.IsCancellationRequested)
				{
					var client = await listener.AcceptTcpClientAsync(ct);
					_ = ServeClientAsync(client, ct);
				}
			}
			catch { /* listener stopped */ }
		}

		private async Task ServeClientAsync(TcpClient client, CancellationToken ct)
		{
			// Bounded per-client queue: a stalled client drops old audio
			// instead of backing up the capture thread
			var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
			{
				FullMode = BoundedChannelFullMode.DropOldest
			});

			lock (_clientsLock) _clients.Add(channel);

			try
			{
				client.NoDelay = true;
				var stream = client.GetStream();

				// Drain the request; we serve the live stream regardless of path
				var reqBuf = new byte[4096];
				await stream.ReadAsync(reqBuf, ct);

				var header =
					"HTTP/1.0 200 OK\r\n" +
					"Content-Type: audio/wav\r\n" +
					"Cache-Control: no-cache, no-store\r\n" +
					"Connection: close\r\n" +
					"\r\n";
				await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
				await stream.WriteAsync(BuildWavHeader(_sourceFormat!), ct);

				await foreach (var chunk in channel.Reader.ReadAllAsync(ct))
					await stream.WriteAsync(chunk, ct);
			}
			catch { /* client disconnected or server stopping */ }
			finally
			{
				lock (_clientsLock) _clients.Remove(channel);
				client.Dispose();
			}
		}

		private static byte[] BuildWavHeader(WaveFormat src)
		{
			int channels = src.Channels;
			int rate = src.SampleRate;
			const short bits = 16;
			short blockAlign = (short)(channels * bits / 8);
			int byteRate = rate * blockAlign;

			using var ms = new MemoryStream();
			using var w = new BinaryWriter(ms);
			w.Write(Encoding.ASCII.GetBytes("RIFF"));
			w.Write(0xFFFFFFFF);                    // unknown length: live stream
			w.Write(Encoding.ASCII.GetBytes("WAVE"));
			w.Write(Encoding.ASCII.GetBytes("fmt "));
			w.Write(16);
			w.Write((short)1);                      // PCM
			w.Write((short)channels);
			w.Write(rate);
			w.Write(byteRate);
			w.Write(blockAlign);
			w.Write(bits);
			w.Write(Encoding.ASCII.GetBytes("data"));
			w.Write(0xFFFFFFFF);                    // unknown length: live stream
			w.Flush();
			return ms.ToArray();
		}

		public void Stop()
		{
			try { _cts?.Cancel(); } catch { }
			try { _listener?.Stop(); } catch { }
			_listener = null;
			_cts = null;
			lock (_clientsLock) _clients.Clear();
		}

		public void Dispose() => Stop();
	}
}
