using System.Globalization;
using System.Net;

namespace DpiBypass.Core.Config;

/// <summary>Finds the site in what somebody typed or pasted into the box.</summary>
public static class DomainName
{
    private const int LongestName = 253;

    private static readonly IdnMapping Idn = new() { UseStd3AsciiRules = true };

    /// <summary>
    /// The bare name of the site, as it travels on the wire, or null when there is none.
    /// </summary>
    /// <remarks>
    /// People copy the address bar. "https://www.ornek.com/sayfa" used to go on the list as
    /// it was, and an entry with a slash in it never matches a connection: the site stayed
    /// closed while the app said it was protected.
    /// </remarks>
    public static string? FromInput(string? text)
    {
        // Lower-casing turns the Turkish capital into two characters, and "DİSCORD.COM" is
        // what a Turkish keyboard types with caps lock on.
        var name = (text ?? string.Empty).Trim().Trim('"', '\'', '<', '>').Replace('İ', 'i').ToLowerInvariant();

        var scheme = name.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) name = name[(scheme + 3)..];

        var end = name.IndexOfAny(['/', '\\', '?', '#']);
        if (end >= 0) name = name[..end];

        name = name[(name.LastIndexOf('@') + 1)..];

        var port = name.LastIndexOf(':');
        if (port >= 0)
        {
            if (!name[(port + 1)..].All(char.IsAsciiDigit)) return null;
            name = name[..port];
        }

        if (name.StartsWith("*.", StringComparison.Ordinal)) name = name[2..];
        name = name.Trim('.');
        if (name.StartsWith("www.", StringComparison.Ordinal) && name.IndexOf('.', 4) > 0) name = name[4..];

        if (!name.Contains('.') || name.Any(char.IsWhiteSpace) || IPAddress.TryParse(name, out _)) return null;

        try
        {
            name = Idn.GetAscii(name);
        }
        catch (ArgumentException)
        {
            return null;
        }

        // No top level domain is a number, and a truncated address looks exactly like one.
        return name.Length <= LongestName && !name[(name.LastIndexOf('.') + 1)..].All(char.IsAsciiDigit) ? name : null;
    }
}
