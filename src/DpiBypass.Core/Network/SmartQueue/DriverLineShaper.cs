using System.Runtime.InteropServices;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Vodafone;

namespace DpiBypass.Core.Network.SmartQueue;

/// <summary>What was seen when the line's queue was noticed.</summary>
/// <param name="UnevenMs">How far a quiet ping usually lies above the lowest one.</param>
internal readonly record struct LineStart(double QuietMs, double BusyMs, double DownloadBps, double UploadBps, double UnevenMs = 0);

/// <summary>Holds the bulk traffic of one adapter just below the speed of the line.</summary>
internal interface ILineShaper : IDisposable
{
    /// <summary>Hands over one measured round trip, which is what the speed is steered by.</summary>
    void Report(double roundTripMs);

    /// <summary>Bits per second each direction is held to, or zero.</summary>
    (double Download, double Upload) Limits { get; }

    /// <summary>Slowing down did not help: something else fills the line.</summary>
    bool IsHelpless { get; }

    /// <summary>It stopped by itself; the traffic is flowing as if it had never been there.</summary>
    bool HasEnded { get; }
}

/// <summary>
/// The Rust queue (<c>smart.rs</c>) on a WinDivert handle.
/// </summary>
/// <remarks>
/// Only packets large enough to be part of a transfer are taken from the kernel. Game,
/// voice and name packets, and the acknowledgements of a download, are never diverted;
/// with the queue in front of the modem gone they simply arrive sooner. If the process
/// ends or the queue fails, the handle closes and Windows carries on by itself.
/// </remarks>
internal sealed unsafe class DriverLineShaper : ILineShaper
{
    /// <summary>After the engine (1000) and the hotspot rule (500), so it sees what really leaves.</summary>
    internal const short FilterPriority = 400;

    /// <summary>Slots of the shared block, which mirrors <c>Shared</c> in smart.rs.</summary>
    private const int RoundTrip = 0, RoundTrips = 1, Limit = 2, Carried = 4, Packets = 6, Dropped = 7, Largest = 8, Helpless = 10, Jitter = 11, Busy = 12, Swing = 13, Slots = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct Start
    {
        public double QuietMs;
        public double BusyMs;
        public double UnevenMs;
        public double Download;
        public double Upload;
        public uint Mtu;
        public uint Reserved;
    }

    private readonly long[] _shared = GC.AllocateArray<long>(Slots, pinned: true);
    private readonly WinDivertHandle _handle;
    private readonly Thread _worker;
    private readonly Action<string>? _log;
    private volatile bool _ended;

    public DriverLineShaper(int interfaceIndex, int mtu, LineStart start, Action<string>? log = null)
    {
        _log = log;
        if (NativeTtlLoop.TryGet(out var problem) is not { } library)
        {
            throw new DllNotFoundException(problem);
        }

        var (entry, driver) = library.SmartQueue;
        _handle = WinDivertHandle.Open(BuildFilter(interfaceIndex), WinDivertLayer.Network, FilterPriority, WinDivertFlags.None);
        try
        {
            _handle.SetParam(WinDivertParam.QueueLength, 16384);
            _handle.SetParam(WinDivertParam.QueueTime, 1000);
            _handle.SetParam(WinDivertParam.QueueSize, 32 * 1024 * 1024);
        }
        catch (WinDivertException)
        {
            _handle.Dispose();
            throw;
        }

        var native = new Start
        {
            QuietMs = start.QuietMs,
            BusyMs = start.BusyMs,
            UnevenMs = start.UnevenMs,
            Download = start.DownloadBps,
            Upload = start.UploadBps,
            Mtu = (uint)Math.Clamp(mtu, 576, 9000),
        };
        _worker = new Thread(() => Work(entry, driver, native))
        {
            IsBackground = true,
            Name = "DpiBypass.SmartQueue",
            Priority = ThreadPriority.Highest,
        };
        _worker.Start();
    }

    private void Work(nint entry, NativeTtlLoop.Driver driver, Start start)
    {
        var result = -5;
        try
        {
            var run = (delegate* unmanaged<NativeTtlLoop.Driver*, nint, Start*, long*, int>)entry;
            fixed (long* shared = _shared)
            {
                result = run(&driver, _handle.DangerousGetHandle(), &start, shared);
            }
        }
        finally
        {
            if (!_handle.IsShutdown)
            {
                // Nobody reads the handle any more, so it must not go on collecting packets.
                _handle.Dispose();
                _log?.Invoke($"smartqueue: the native queue ended by itself ({result}); traffic is left to Windows.");
            }

            _ended = true;
        }
    }

    public void Report(double roundTripMs)
    {
        Volatile.Write(ref _shared[RoundTrip], (long)(roundTripMs * 1000));
        Interlocked.Increment(ref _shared[RoundTrips]);
    }

    public (double Download, double Upload) Limits
        => (Volatile.Read(ref _shared[Limit]), Volatile.Read(ref _shared[Limit + 1]));

    public bool IsHelpless => Volatile.Read(ref _shared[Helpless]) != 0;

    public bool HasEnded => _ended;

    public override string ToString()
        => $"packets {_shared[Packets]}, dropped {_shared[Dropped]}, largest {_shared[Largest]}/{_shared[Largest + 1]}, "
            + $"carried {_shared[Carried] / 1e6:F1}/{_shared[Carried + 1] / 1e6:F1} Mbit/s, "
            + $"limit {_shared[Limit] / 1e6:F1}/{_shared[Limit + 1] / 1e6:F1} Mbit/s, uneven by {_shared[Jitter] / 1e3:F1} ms, "
            + $"slower by itself when busy {_shared[Busy] / 1e3:F1} ms, speed moves {_shared[Swing] / 10.0:F1}%";

    public void Dispose()
    {
        // Receiving first: what is already waiting in the queue still goes out.
        _handle.ShutdownReceive();
        _worker.Join(TimeSpan.FromSeconds(2));
        _handle.Dispose();
        _worker.Join(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// The packets of a transfer to or from the internet, on one adapter.
    /// </summary>
    /// <remarks>
    /// Small segments are included only for web traffic, where the engine's own split
    /// handshakes have to stay in the order they were sent. Another driver's packets - a
    /// game booster's - are left alone, and so is everything on the local network, which
    /// does not pass the modem's slow side.
    /// </remarks>
    internal static string BuildFilter(int interfaceIndex)
    {
        const string bulk = "((tcp and (tcp.PayloadLength > 500 or (tcp.PayloadLength > 0 and "
            + "(tcp.SrcPort == 443 or tcp.DstPort == 443 or tcp.SrcPort == 80 or tcp.DstPort == 80)))) "
            + "or (udp and udp.PayloadLength > 1000))";
        return $"!loopback and !impostor and ifIdx == {interfaceIndex} and {bulk} and "
            + $"((outbound and {OnTheInternet("DstAddr")}) or (inbound and {OnTheInternet("SrcAddr")}))";
    }

    private static string OnTheInternet(string field)
    {
        static string Outside(string name, string first, string last) => $"({name} < {first} or {name} > {last})";
        var ip = $"ip.{field}";
        return $"((ip and {ip} < 224.0.0.0 and {Outside(ip, "10.0.0.0", "10.255.255.255")} and "
            + $"{Outside(ip, "172.16.0.0", "172.31.255.255")} and {Outside(ip, "192.168.0.0", "192.168.255.255")} and "
            + $"{Outside(ip, "169.254.0.0", "169.254.255.255")}) or (ipv6 and ipv6.{field} < fc00::))";
    }
}
