using System.Text.Json;

namespace DpiBypass.Core.Updates;

/// <summary>A published version, as its release describes it.</summary>
/// <param name="Version">Four numbers; the last is the build that made it.</param>
/// <param name="Size">Exact size of the setup in bytes.</param>
/// <param name="Sha256">Of the setup, in lower case.</param>
/// <param name="Notes">What is new, one short sentence each, written for the user.</param>
public sealed record AppUpdate(Version Version, long Size, string Sha256, IReadOnlyList<string> Notes)
{
    public const string Repository = "https://github.com/ATOMGAMERAGA/DPI-Bypass-Windows";

    /// <summary>Always the newest full release; drafts and previews never appear here.</summary>
    /// <remarks>
    /// A file of the release rather than GitHub's API: the API allows sixty requests an
    /// hour per address, and mobile operators put thousands of people behind one.
    /// </remarks>
    public static Uri Manifest { get; } = new($"{Repository}/releases/latest/download/update.json");

    public static Uri DownloadPage { get; } = new($"{Repository}/releases/latest");

    private const int MostNotes = 8;
    private const int LongestNote = 220;
    private const long LargestSetup = 400L * 1024 * 1024;

    public string SetupName => $"DpiBypass-Setup-{Version}.exe";

    /// <summary>
    /// Built here and never read from the manifest, so the manifest cannot send the app
    /// anywhere else.
    /// </summary>
    public Uri Setup => new($"{Repository}/releases/download/v{Version}/{SetupName}");

    /// <summary>
    /// Whether this is newer than what is running. A build made outside the release
    /// pipeline has no build number and is never told to replace itself.
    /// </summary>
    public bool IsNewerThan(Version? running) => running is { Revision: > 0 } && Version > running;

    /// <summary>Null for anything that is not a complete, sensible description.</summary>
    public static AppUpdate? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (!Version.TryParse(root.GetProperty("version").GetString(), out var version) || version.Revision < 0
                || !root.GetProperty("size").TryGetInt64(out var size) || size is <= 0 or > LargestSetup
                || root.GetProperty("sha256").GetString() is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit))
            {
                return null;
            }

            var notes = root.TryGetProperty("notes", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                    .Where(note => note.ValueKind == JsonValueKind.String)
                    .Select(note => note.GetString()!.ReplaceLineEndings(" ").Trim())
                    .Where(note => note.Length > 0)
                    .Select(note => note.Length > LongestNote ? note[..LongestNote].TrimEnd() + "…" : note)
                    .Take(MostNotes)
                    .ToArray()
                : [];

            return new AppUpdate(version, size, hash.ToLowerInvariant(), notes);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
