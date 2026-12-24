using System.Globalization;

namespace Eap.Contracts;

/// <summary>S2F23 DSPER（取樣週期）的 8 字元格式 hhmmsscc。</summary>
public static class TracePeriod
{
    public static string Format(double seconds)
    {
        var span = TimeSpan.FromMilliseconds(Math.Round(seconds * 100) * 10);
        return $"{(int)span.TotalHours:00}{span.Minutes:00}{span.Seconds:00}{span.Milliseconds / 10:00}";
    }

    public static double? Parse(string text) =>
        text.Length == 8 && text.All(char.IsAsciiDigit)
            ? int.Parse(text[..2], CultureInfo.InvariantCulture) * 3600 + int.Parse(text[2..4], CultureInfo.InvariantCulture) * 60
                + int.Parse(text[4..6], CultureInfo.InvariantCulture) + int.Parse(text[6..], CultureInfo.InvariantCulture) / 100.0
            : null;
}
