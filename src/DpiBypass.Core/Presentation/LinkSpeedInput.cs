using System.Globalization;

namespace DpiBypass.Core.Presentation;

/// <summary>Reads a line speed the way people type one.</summary>
public static class LinkSpeedInput
{
    /// <param name="value">What was read, or null for an empty box: "measure it yourself".</param>
    /// <returns>
    /// False when the text is not a speed. The caller keeps the number it has: clearing it
    /// silently would look as though the typing had been accepted.
    /// </returns>
    public static bool TryRead(string? text, out double? value)
    {
        value = null;
        var trimmed = (text ?? string.Empty).Trim();
        foreach (var unit in new[] { "Mbit/s", "Mbps", "Mbit", "Mb" })
        {
            if (trimmed.EndsWith(unit, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^unit.Length].TrimEnd();
                break;
            }
        }

        if (trimmed.Length == 0)
        {
            return true;
        }

        // 7.5 and 7,5 are the same speed whichever of the two this Windows writes.
        if (!double.TryParse(trimmed.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            || number is not (> 0 and <= 100_000))
        {
            return false;
        }

        value = number;
        return true;
    }
}
