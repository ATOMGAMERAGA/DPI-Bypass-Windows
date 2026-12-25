using System.Collections.ObjectModel;

namespace DpiBypass.Core.Presentation;

public static class ListSync
{
    /// <summary>
    /// Turns a list on screen into <paramref name="wanted"/> by touching only what differs.
    /// </summary>
    /// <remarks>
    /// Emptying a bound list and putting the same rows back drops the selection, closes an
    /// open drop-down and tells the setting behind it that nothing is chosen any more - every
    /// second, for lists that follow the engine. A row that has not changed is left alone.
    /// </remarks>
    /// <returns>Whether anything changed.</returns>
    public static bool Become<T>(this ObservableCollection<T> shown, IReadOnlyList<T> wanted)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(wanted);

        if (shown.SequenceEqual(wanted))
        {
            return false;
        }

        var keep = new HashSet<T>(wanted);
        for (var i = shown.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(shown[i]))
            {
                shown.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < shown.Count && EqualityComparer<T>.Default.Equals(shown[i], wanted[i]))
            {
                continue;
            }

            var from = -1;
            for (var j = i + 1; j < shown.Count && from < 0; j++)
            {
                if (EqualityComparer<T>.Default.Equals(shown[j], wanted[i])) from = j;
            }

            if (from >= 0) shown.Move(from, i);
            else shown.Insert(i, wanted[i]);
        }

        while (shown.Count > wanted.Count)
        {
            shown.RemoveAt(shown.Count - 1);
        }

        return true;
    }
}
