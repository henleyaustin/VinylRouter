# Vinyl Router

A small Windows app I built for my turntable. It takes the audio into my PC, plays it
through whatever speakers I want (including my Google Home group), and figures out what
song is spinning so the title and album art can sit on a screen. Nice for a quick glance,
or so people at a party can see what's playing.

I collect vinyl for the texture and the ritual of it, but I still live in a digital age.
This is the bridge.

![Vinyl Router](docs/screenshot.png)

## What it does

- Routes any audio input (like a USB turntable) to any output device
- Casts straight to Google Cast speakers and speaker groups. No virtual audio driver
  needed, the app finds devices over mDNS and hosts its own audio stream
- Identifies the current song with Shazam fingerprinting and shows the title, artist,
  album, year and cover art on a spinning record
- Input gain for quiet sources, adjustable buffer, live level meters
- Remembers your devices and settings between sessions

## Running it

Windows 10/11 and .NET 8. Open `VinylRouter.csproj` in Visual Studio 2022 or run
`dotnet build`.

Pick an input and an output (local devices and Cast targets are in the same list) and hit
Start. The first time you cast, let the app through Windows Firewall so the speakers can
reach the stream. Casting has a few seconds of delay. That's Chromecast buffering, the
buffer slider can't do anything about it.

## How the song ID works

The audio is fingerprinted locally (FFT, spectral peaks, Shazam's signature format) and
matched against Shazam's servers. The fingerprinting and API code is adapted from
[shazam-for-real](https://github.com/AlekseyMartynov/shazam-for-real) by Aleksey Martynov,
see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Fair warning: this talks to Shazam's private, undocumented API. It's unofficial, the app
rate limits itself, and it could stop working any day. Personal and educational use.

## License

MIT, except the adapted files listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), which are ISC.
