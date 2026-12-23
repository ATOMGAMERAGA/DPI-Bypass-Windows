using System.Text.Json.Serialization;

namespace DpiBypass.Core.Network.SmartQueue;

/// <summary>What the smart queue is doing about the line right now.</summary>
public enum SmartQueueState
{
    Off = 0,

    /// <summary>The line is quiet, so nothing is delayed and nothing is touched.</summary>
    Waiting,

    /// <summary>Something is using the line; the round trip is being watched.</summary>
    Watching,

    /// <summary>The line's queue is being held empty.</summary>
    Working,

    /// <summary>The line is slow because of something this computer does not send or ask for.</summary>
    NotOurs,

    /// <summary>Nothing on the internet answers a measurement, or the driver would not start.</summary>
    Unavailable,
}

/// <summary>What was measured and what is being done, for the card and the command line.</summary>
/// <remarks>
/// Both sides of the comparison are the same measurement of the same line while it was
/// busy: <see cref="BusyBeforeMs"/> just before the queue was taken over and
/// <see cref="BusyAfterMs"/> while it was held. Neither is ever estimated.
/// </remarks>
public sealed record SmartQueueView
{
    public static readonly SmartQueueView Off = new();

    public SmartQueueState State { get; init; }

    /// <summary>The round trip while the line is quiet.</summary>
    public double? QuietMs { get; init; }

    public double? NowMs { get; init; }

    public double? BusyBeforeMs { get; init; }

    public double? BusyAfterMs { get; init; }

    public DateTimeOffset? MeasuredAt { get; init; }

    /// <summary>What each direction is held to, or null while it is left alone.</summary>
    public double? DownloadLimitMbps { get; init; }

    public double? UploadLimitMbps { get; init; }

    /// <summary>What the difference is, once there are both halves and there is one.</summary>
    [JsonIgnore]
    public double? SavedMs => BusyBeforeMs is { } before && BusyAfterMs is { } after && before - after >= 5
        ? before - after
        : null;
}
