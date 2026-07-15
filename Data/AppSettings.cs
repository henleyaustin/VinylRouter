using System;
using System.IO;
using System.Text.Json;

namespace VinylRouter.Data
{
	public sealed class AppSettings
	{
		public string? InputDeviceId { get; set; }
		public string? OutputDeviceId { get; set; }
		public double BufferMs { get; set; } = 50;
		public double Gain { get; set; } = 1.0;

		private static string FilePath => Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
			"VinylRouter", "settings.json");

		public static AppSettings Load()
		{
			try
			{
				if (File.Exists(FilePath))
					return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
			}
			catch { /* unreadable/corrupt settings: start from defaults */ }
			return new AppSettings();
		}

		public void Save()
		{
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
				File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
			}
			catch { /* best effort; never block shutdown on this */ }
		}
	}
}
