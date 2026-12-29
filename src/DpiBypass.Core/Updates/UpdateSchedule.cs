namespace DpiBypass.Core.Updates;

/// <summary>When to look for a new version.</summary>
/// <remarks>
/// A look is one file of about a kilobyte, so what bounds how often is GitHub's patience
/// with an address that thousands of people on a mobile operator share, not the line.
/// </remarks>
public static class UpdateSchedule
{
    /// <summary>After a launch; late enough for the window to have been drawn.</summary>
    public static TimeSpan First { get; } = TimeSpan.FromSeconds(8);

    /// <summary>An answer younger than this is not asked for again when the window opens.</summary>
    public static TimeSpan Fresh { get; } = TimeSpan.FromMinutes(5);

    /// <summary>How long to wait after a look.</summary>
    /// <param name="failures">Looks in a row that got no answer; none after one that did.</param>
    /// <remarks>
    /// The first retry is soon because the usual reasons pass quickly: a line that comes up
    /// after the app does, and a release whose files are still being uploaded.
    /// </remarks>
    public static TimeSpan After(int failures) => failures switch
    {
        <= 0 => TimeSpan.FromMinutes(30),
        1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromMinutes(10),
    };

    /// <summary>Whether opening the window or waking the computer is a reason to look now.</summary>
    /// <param name="sinceAnswer">Null when there has been no answer yet.</param>
    public static bool IsDue(TimeSpan? sinceAnswer) => sinceAnswer is not { } age || age >= Fresh;
}
