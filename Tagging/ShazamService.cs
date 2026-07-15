// Adapted from shazam-for-real by Aleksey Martynov (ISC license)
// https://github.com/AlekseyMartynov/shazam-for-real — see THIRD-PARTY-NOTICES.md

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using VinylRouter.Data;

namespace VinylRouter.Tagging
{
	static class ShazamService
	{
		const string COUNTRY = "US";

		static readonly HttpClient HTTP = new HttpClient();
		static readonly string INSTALLATION_ID = Guid.NewGuid().ToString();

		static ShazamService()
		{
			HTTP.DefaultRequestHeaders.UserAgent.ParseAdd("curl/7");
		}

		public static async Task<ShazamResult> SendRequestAsync(string tagId, int samplems, byte[] sig)
		{
			using var payloadStream = new MemoryStream();
			using var payloadWriter = new Utf8JsonWriter(payloadStream);

			payloadWriter.WriteStartObject();
			payloadWriter.WritePropertyName("signatures");
			payloadWriter.WriteStartArray();
			payloadWriter.WriteStartObject();
			payloadWriter.WriteString("uri", "data:audio/vnd.shazam.sig;base64," + Convert.ToBase64String(sig));
			payloadWriter.WriteNumber("samplems", samplems);
			payloadWriter.WriteEndObject();
			payloadWriter.WriteEndArray();
			payloadWriter.WriteString("timezone", "GMT");
			payloadWriter.WriteEndObject();
			payloadWriter.Flush();

			var url = "https://amp.shazam.com/match/v1/en/" + COUNTRY + "/android/" + INSTALLATION_ID + "/" + tagId;
			var postData = new ByteArrayContent(payloadStream.GetBuffer(), 0, (int)payloadStream.Length);
			postData.Headers.ContentType = new MediaTypeHeaderValue("application/json");

			var result = new ShazamResult();

			var res = await HTTP.PostAsync(url, postData);
			var jsonBytes = await res.Content.ReadAsByteArrayAsync();


#if DEBUG
			// 1) raw text
			var raw = Encoding.UTF8.GetString(jsonBytes);

			// 2) pretty text (nice for the Output window or a log file)
			string pretty;
			try
			{
				using var doc = JsonDocument.Parse(jsonBytes);
				pretty = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
			}
			catch
			{
				pretty = raw;
			}

			Debug.WriteLine("SHZ RAW: " + raw);
			Debug.WriteLine("SHZ PRETTY:\n" + pretty);

			// or persist to inspect:
			// File.WriteAllText(@"C:\temp\shazam_last.json", pretty);

			// or break right here to inspect `raw`, `pretty`, `res.Headers`, etc.
			// Debugger.Break();
#endif
			if (!res.IsSuccessStatusCode)
				throw new HttpRequestException($"Shazam returned {(int)res.StatusCode} {res.ReasonPhrase}");

			var obj = ParseJson(jsonBytes);

			PopulateResult(obj, result);

			return result;
		}

		static JsonElement ParseJson(byte[] json)
		{
			var reader = new Utf8JsonReader(json.AsSpan());
			return JsonElement.ParseValue(ref reader);
		}

		static void PopulateResult(JsonElement rootElement, ShazamResult result)
		{
			if (rootElement.TryGetProperty("retryms", out var retryMs) && retryMs.TryGetInt32(out var retryValue))
				result.RetryMs = retryValue;

			if (!rootElement.TryGetProperty("results", out var resultsElement))
				return;

			PopulateID(resultsElement, result);

			if (!string.IsNullOrEmpty(result.ID))
			{
				result.Success = true;
				PopulateAttributes(rootElement, result);
			}
		}

		static void PopulateID(JsonElement resultsElement, ShazamResult result)
		{
			if (!resultsElement.TryGetProperty("matches", out var matchesElement))
				return;

			if (TryGetFirstItemID(matchesElement, out var id))
			{
				result.ID = id;
			}
		}

		static void PopulateAttributes(JsonElement rootElement, ShazamResult result)
		{
			if (!TryGetNestedProperty(rootElement, ["resources", "shazam-songs", result.ID], out var shazamSongElement))
				return;

			if (!shazamSongElement.TryGetProperty("attributes", out var attrs)) return;

			if (attrs.TryGetProperty("title", out var t)) result.Title = t.GetString();
			if (attrs.TryGetProperty("artist", out var a)) result.Artist = a.GetString();
			if (attrs.TryGetProperty("webUrl", out var u)) result.Url = ImproveUrl(u.GetString());

			if (attrs.TryGetProperty("images", out var imgs))
			{
				if (imgs.TryGetProperty("coverArt", out var ca)) result.CoverUrl = ca.GetString();
				if (imgs.TryGetProperty("coverArtHq", out var hq)) result.CoverHqUrl = hq.GetString();
			}

			if (attrs.TryGetProperty("artwork", out var art))
			{
				if (art.TryGetProperty("url", out var artUrl))
					result.ArtworkUrl = SubstituteArtworkSize(artUrl.GetString(), 800, 800);
				if (art.TryGetProperty("bgColor", out var bg)) result.ArtworkBgColor = "#" + bg.GetString();
				if (art.TryGetProperty("textColor1", out var c1)) result.ArtworkTextColor1 = "#" + c1.GetString();
			}

			if (attrs.TryGetProperty("genres", out var g) && g.TryGetProperty("primary", out var gp))
				result.Genre = gp.GetString();
			if (attrs.TryGetProperty("label", out var lbl)) result.Label = lbl.GetString();
			if (attrs.TryGetProperty("explicit", out var ex)) result.Explicit = ex.GetBoolean();
			if (attrs.TryGetProperty("isrc", out var isrc)) result.Isrc = isrc.GetString();

			// streaming preview
			if (attrs.TryGetProperty("streaming", out var st))
				if (st.TryGetProperty("preview", out var pv))
					result.PreviewUrl = pv.GetString();

			// meta
			if (shazamSongElement.TryGetProperty("meta", out var meta))
			{
				if (meta.TryGetProperty("matchOffset", out var mo)) result.MatchOffsetSec = mo.GetDouble();
				if (meta.TryGetProperty("duration", out var dur)) result.DurationSec = dur.GetDouble();
				if (meta.TryGetProperty("timeSkew", out var ts)) result.TimeSkewSec = ts.GetDouble();

			}

			// Apple song id (you already do this)
			PopulateAppleID(shazamSongElement, result);

			// Album info: relationships.albums -> resources.albums
			if (shazamSongElement.TryGetProperty("relationships", out var rels))
			{
				if (TryGetNestedProperty(rels, ["albums", "data"], out var albumsArr) &&
					TryGetFirstItemID(albumsArr, out var albumId) &&
					TryGetNestedProperty(rootElement, ["resources", "albums", albumId, "attributes"], out var albAttrs))
				{
					if (albAttrs.TryGetProperty("name", out var an)) result.AlbumName = an.GetString();
					if (albAttrs.TryGetProperty("releaseDate", out var rd)) result.AlbumYear = rd.GetString();
				}
			}

			// Prefer share link if present (nicer)
			if (attrs.TryGetProperty("share", out var share) && share.TryGetProperty("href", out var href))
				result.Url = href.GetString() ?? result.Url;

			if (result.DurationSec <= 0)
				result.DurationSec = (GetQueryIntMs(result.Url, "trackLength") ?? 0) / 1000.0;
			if (result.MatchOffsetSec <= 0)
				result.MatchOffsetSec = (GetQueryIntMs(result.Url, "offsetInMilliseconds") ?? 0) / 1000.0;
		}

		static string SubstituteArtworkSize(string url, int w, int h)
			=> url?.Replace("{w}", w.ToString()).Replace("{h}", h.ToString()) ?? "";

		static int? GetQueryIntMs(string url, string key)
		{
			var q = url?.Split('?', 2).ElementAtOrDefault(1);
			if (string.IsNullOrEmpty(q)) return null;
			foreach (var kv in q.Split('&'))
			{
				var parts = kv.Split('=', 2);
				if (parts.Length == 2 && parts[0] == key && int.TryParse(Uri.UnescapeDataString(parts[1]), out var v))
					return v;
			}
			return null;
		}


		static string ImproveUrl(string url)
		{
			if (string.IsNullOrEmpty(url))
				return "";

			var qsIndex = url.IndexOf('?');
			if (qsIndex > -1)
				url = url.Substring(0, qsIndex);

			// make slug readable
			url = Uri.UnescapeDataString(url);

			return url;
		}

		static string ExtractSlug(string url)
		{
			return url.Substring(1 + url.LastIndexOf('/'));
		}

		static void PopulateAppleID(JsonElement shazamSongElement, ShazamResult result)
		{
			if (!shazamSongElement.TryGetProperty("relationships", out var relsElement))
				return;

			if (TryGetNestedProperty(relsElement, ["songs", "data"], out var songsElement))
			{
				if (TryGetFirstItemID(songsElement, out var appleId))
				{
					result.AppleSongID = appleId;
				}
			}
		}

		static bool TryGetFirstItemID(JsonElement array, out string id)
		{
			if (array.ValueKind == JsonValueKind.Array && array.GetArrayLength() > 0)
			{
				if (array[0].TryGetProperty("id", out var itemElement))
				{
					id = itemElement.GetString();
					return true;
				}
			}
			id = default;
			return false;
		}

		static bool TryGetNestedProperty(JsonElement element, string[] names, out JsonElement value)
		{
			foreach (var name in names)
			{
				if (!element.TryGetProperty(name, out element))
				{
					value = default;
					return false;
				}
			}
			value = element;
			return true;
		}
	}
}
