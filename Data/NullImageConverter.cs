using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace VinylRouter.Data
{
	/// String URL → ImageSource that tolerates null/empty (returns null,
	/// which is a valid "no image" for Image/ImageBrush). WPF's default
	/// ImageSourceConverter throws on null and litters the binding trace.
	public sealed class NullImageConverter : IValueConverter
	{
		public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
		{
			if (value is string s && !string.IsNullOrWhiteSpace(s) &&
				Uri.TryCreate(s, UriKind.Absolute, out var uri))
			{
				try { return new BitmapImage(uri); }
				catch { /* bad URL: just show nothing */ }
			}
			return null;
		}

		public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
			=> throw new NotSupportedException();
	}
}
