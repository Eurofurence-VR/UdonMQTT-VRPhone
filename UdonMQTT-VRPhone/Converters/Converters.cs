using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace VRPhoneGUI.Converters
{
    /// <summary>Converts bool to indicator brush: true=green, false=red.</summary>
    public class BoolToStatusBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool ok = value is bool b && b;
            return ok
                ? new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E))
                : new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts bool to short status text. Optional parameter: "TrueText|FalseText".
    /// Defaults: true→"Connected", false→"Disconnected".
    /// </summary>
    public class BoolToStatusTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool ok = value is bool b && b;
            if (parameter is string parts)
            {
                var split = parts.Split('|');
                return ok ? split[0] : (split.Length > 1 ? split[1] : "No");
            }
            return ok ? "Connected" : "Disconnected";
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>Inverts a bool value.</summary>
    public class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b ? !b : value;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b ? !b : value;
    }

    /// <summary>Converts bool to Visibility: true=Visible, false=Collapsed.</summary>
    public class BoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b && b ? Visibility.Visible : Visibility.Collapsed;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>Converts bool to Visibility: true=Collapsed, false=Visible.</summary>
    public class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>Converts uptime seconds (double) to HH:mm:ss or mm:ss.</summary>
    public class UptimeConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is double seconds)
            {
                var ts = TimeSpan.FromSeconds(seconds);
                return ts.TotalHours >= 1
                    ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                    : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
            }
            return "00:00";
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Maps a call-state string to a SolidColorBrush for coloring the call state display.
    /// </summary>
    public class CallStateBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string state = value is string s ? s.ToLowerInvariant() : "unknown";
            return state switch
            {
                "incall"   => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)), // green
                "incoming" => new SolidColorBrush(Color.FromRgb(0xF1, 0x3C, 0xA3)), // hot pink
                "dialing"  => new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x33)), // festival amber
                "ringing"  => new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x33)), // festival amber
                "ended"    => new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), // red
                "idle"     => new SolidColorBrush(Color.FromRgb(0x7A, 0x8F, 0xA0)), // cool slate
                "reset"    => new SolidColorBrush(Color.FromRgb(0x7A, 0x8F, 0xA0)), // cool slate
                _          => new SolidColorBrush(Color.FromRgb(0x7A, 0x8F, 0xA0)), // cool slate
            };
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>Capitalizes the first letter of a string.</summary>
    public class CapitalizeConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string s && s.Length > 0)
                return char.ToUpperInvariant(s[0]) + s[1..];
            return value ?? "";
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Returns Hot Pink when the named property is in the changed set; Cool Slate otherwise.
    /// Value: IReadOnlySet&lt;string&gt;, Parameter: property name.
    /// </summary>
    public class ChangedPropertyBrushConverter : IValueConverter
    {
        private static readonly SolidColorBrush Changed   = new(Color.FromRgb(0xF1, 0x3C, 0xA3));
        private static readonly SolidColorBrush Unchanged = new(Color.FromRgb(0x7A, 0x8F, 0xA0));

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is IReadOnlySet<string> set && parameter is string key)
                return set.Contains(key) ? Changed : Unchanged;
            return Unchanged;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>Returns red when error count > 0, accent purple otherwise.</summary>
    public class ErrorCountBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            long count = value is long l ? l : 0;
            return count > 0
                ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
                : new SolidColorBrush(Color.FromRgb(0xF1, 0x3C, 0xA3));
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>Call-log outcome colouring: green = talked, amber = in progress,
    /// red = never connected (missed, busy, no ingame phone, MQTT offline).</summary>
    public class CallOutcomeBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string outcome = value is string s ? s.ToLowerInvariant() : string.Empty;
            return outcome switch
            {
                "answered" => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)), // green
                "ringing"  => new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x33)), // festival amber
                _          => new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), // red
            };
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
