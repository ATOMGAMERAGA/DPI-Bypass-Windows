namespace DpiBypass.Core.Presentation;

/// <summary>
/// One line on screen with two authors: what the engine keeps saying, and the answer to
/// what the user has just done.
/// </summary>
/// <remarks>
/// The engine is read every second, so an answer written straight onto the line was gone
/// before anybody could read it. An answer now stays until it has had its time and the
/// engine has something new to say.
/// </remarks>
public sealed class StandingLine(TimeProvider? clock = null)
{
    /// <summary>Long enough for the longest of these sentences, read slowly.</summary>
    private static readonly TimeSpan ReadingTime = TimeSpan.FromSeconds(12);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private string? _engine;
    private string? _answer;
    private long _answeredAt;

    /// <summary>The answer to something the user did.</summary>
    /// <param name="engine">What the engine is saying at this moment, which is not news.</param>
    public string Answer(string text, string engine)
    {
        _answer = text;
        _engine = engine;
        _answeredAt = _clock.GetTimestamp();
        return text;
    }

    /// <summary>What to show, now that the engine says <paramref name="text"/>.</summary>
    public string Engine(string text)
    {
        if (_answer is null || text != _engine && _clock.GetElapsedTime(_answeredAt) >= ReadingTime)
        {
            _engine = text;
            _answer = null;
            return text;
        }

        return _answer;
    }

    /// <summary>The user has moved on to something else.</summary>
    public void Forget() => _answer = null;
}
