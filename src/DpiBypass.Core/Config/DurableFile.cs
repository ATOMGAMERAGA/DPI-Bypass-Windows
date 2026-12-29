namespace DpiBypass.Core.Config;

/// <summary>The two halves of replacing a small file that has to survive.</summary>
internal static class DurableFile
{
    private const int ReadAttempts = 20;

    /// <summary>
    /// Writes the whole text and does not return before the disk has it.
    /// </summary>
    /// <remarks>
    /// A rename can reach the disk before the contents of the file it renames. A power
    /// cut in between leaves the right name on a file full of zeroes, which reads as
    /// "every setting is gone".
    /// </remarks>
    public static void WriteText(string path, string text)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using (var writer = new StreamWriter(stream, leaveOpen: true))
        {
            writer.Write(text);
        }

        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Reads the whole text, waiting out another program that has the file for a moment.
    /// </summary>
    /// <remarks>
    /// Giving up at once meant starting with defaults, and the next change written over
    /// the settings that had only been busy.
    /// </remarks>
    public static string ReadText(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException ex) when (attempt < ReadAttempts
                && ex is not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(50);
            }
        }
    }
}
