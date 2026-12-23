using System.Buffers;
using System.Buffers.Binary;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Net;

namespace DpiBypass.Core.Engine;

internal delegate bool PacketSender(
    ReadOnlySpan<byte> packet,
    ref WinDivertAddress address,
    out int error);

internal readonly record struct TcpHandshakeDecision(
    TcpIpPacket Packet,
    bool IsHandshake,
    bool IsTls,
    string? HostName,
    bool ShouldProtect);

/// <summary>
/// The packet path.
/// </summary>
/// <remarks>
/// <para>
/// Only the opening message of a TCP connection is ever changed, and only when it is
/// a TLS ClientHello or a plaintext HTTP request head. A ClientHello may span two
/// packets, so the filter also takes short packets on port 443 that do not start a TLS
/// record; apart from that second half, those are the tail ends of uploads, and they are
/// passed on as they came. Everything else - every ACK, full-size upload packets, every
/// download, ordinary UDP, all ICMP - never enters this process. That is deliberate:
/// ping, voice traffic and download throughput are untouched.
/// </para>
/// <para>
/// Almost no per-connection state is kept either. A ClientHello is self-identifying,
/// so the only memory is a short, bounded list of connections rewritten in the last
/// few seconds - which is what stops a game booster's packet driver and this engine
/// from handing the same handshake back and forth.
/// </para>
/// </remarks>
public sealed class BypassEngine : IDisposable
{
    /// <summary>
    /// The preferred kernel filter. It mirrors the user-mode handshake checks so
    /// established HTTP/HTTPS payload does not cross the user-mode packet path.
    /// </summary>
    private const string HandshakeFilter =
        "outbound and !loopback and tcp and ("
        + "(tcp.DstPort == 443 and tcp.PayloadLength >= 6 and tcp.Payload[0] == 0x16 and tcp.Payload[5] == 0x01)"
        // The second half of a ClientHello: the end of a write, shorter than a full packet,
        // and not the start of a TLS record (which reads type, 0x03, 0x00-0x04).
        + " or (tcp.DstPort == 443 and tcp.Psh and tcp.PayloadLength > 2 and tcp.PayloadLength < 1200"
        + " and (tcp.Payload[1] != 0x03 or tcp.Payload[2] > 0x04))"
        + " or (tcp.DstPort == 80 and tcp.PayloadLength >= 5 and ("
        + "tcp.Payload[0] == 0x47 or tcp.Payload[0] == 0x50 or tcp.Payload[0] == 0x48 or tcp.Payload[0] == 0x44"
        + " or tcp.Payload[0] == 0x4F or tcp.Payload[0] == 0x54 or tcp.Payload[0] == 0x43))"
        + ")";

    /// <summary>Fallbacks for WinDivert builds that reject payload indexing.</summary>
    private const string TcpFilter =
        "outbound and !loopback and ip and tcp and (tcp.DstPort == 443 or tcp.DstPort == 80) and tcp.PayloadLength > 0";

    private const string TcpFilterV6 =
        "outbound and !loopback and tcp and (tcp.DstPort == 443 or tcp.DstPort == 80) and tcp.PayloadLength > 0";

    internal static IReadOnlyList<string> TcpFilterLadder => [HandshakeFilter, TcpFilter, TcpFilterV6];

    /// <summary>
    /// Only QUIC long header packets with an Initial type reach user mode. Filtering
    /// on the first payload byte in the kernel means an established QUIC session (a
    /// short header, first byte 0x40-0x7F) is never diverted at all, so watching a
    /// video over QUIC costs nothing even when suppression is switched on.
    /// </summary>
    private const string QuicFilter =
        "outbound and !loopback and !impostor and udp and udp.DstPort == 443 and udp.PayloadLength > 32 "
        + "and ((udp.Payload[0] >= 0xC0 and udp.Payload[0] <= 0xCF) "
        + "or (udp.Payload[0] >= 0xD0 and udp.Payload[0] <= 0xDF))";

    /// <summary>Used if the driver rejects payload indexing in a filter.</summary>
    private const string QuicFilterFallback = "outbound and !loopback and !impostor and udp and udp.DstPort == 443 and udp.PayloadLength > 32";

    /// <summary>
    /// Exposed so the fast-path tests can pin how narrow the UDP side stays.
    /// </summary>
    /// <remarks>
    /// Ordinary UDP is what games and voice use. Everything here is destination port 443
    /// and, on the preferred filter, a QUIC long header Initial byte - so an established
    /// QUIC session, and every game protocol, is never copied to user mode at all.
    /// </remarks>
    internal static IReadOnlyList<string> QuicFilterLadder => [QuicFilter, QuicFilterFallback];

    private const int MaxPacket = 65535;

    /// <summary>The most payload an ordinary Ethernet packet can carry.</summary>
    private const int LargestPayload = 1460;

    /// <summary>What a piece is held to when the network card was going to do the cutting.</summary>
    private const int SafePayload = 1360;

    /// <summary>What every IPv4 and IPv6 line has to be able to carry.</summary>
    private const int SmallestPayload = 536;

    /// <summary>How many receive errors in a row before the handle is treated as finished.</summary>
    private const int MaxConsecutiveReceiveFailures = 8;

    /// <summary>How many rewrite failures in a row before the filter is released.</summary>
    private const int MaxConsecutiveRewriteFailures = 16;

    /// <summary>How long a worker must survive for its restart budget to be forgiven.</summary>
    private static readonly TimeSpan HealthyWorkerLifetime = TimeSpan.FromMinutes(1);

    /// <summary>How many times a dead worker is replaced before the handle is given up on.</summary>
    private const int MaxWorkerRestarts = 8;

    /// <summary>Breathing space between a worker dying and its replacement starting.</summary>
    private static readonly TimeSpan RestartPause = TimeSpan.FromMilliseconds(250);

    private readonly TargetMatcher _matcher;
    private readonly ProcessPortMap? _portMap;
    private readonly Action<string>? _log;
    private readonly Lock _workerGate = new();

    /// <summary>
    /// Serialises opening and closing the driver.
    /// </summary>
    /// <remarks>
    /// Start and stop used to be reached only from the service's own gate, one at a time.
    /// The watchdog reopens a filter that released itself, and it does so from a
    /// background tick rather than from that gate, so a restart and a shutdown can now
    /// arrive at the same moment. Reentrant on purpose: a restart is a stop and a start.
    /// </remarks>
    private readonly Lock _lifecycleGate = new();
    private readonly List<Thread> _workers = [];

    /// <summary>
    /// Connections whose handshake was rewritten in the last few seconds, keyed by
    /// local and remote port, with the time it happened.
    /// </summary>
    /// <remarks>
    /// Game boosters (ExitLag, GearUP…) run their own packet drivers, and Discord's
    /// handshake reaches this engine having already been re-injected by one of them -
    /// WinDivert flags it an impostor. Those have to be taken, or Discord is simply not
    /// protected while a booster runs. But the booster can also pick up the segments
    /// this engine injects and re-inject them in turn, and a split first segment still
    /// looks like a ClientHello. Without this memory each round trip would be split
    /// again until WinDivert's TTL guard killed the packet. An impostor handshake for a
    /// connection rewritten moments ago is therefore passed through untouched.
    /// </remarks>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, long> _recentRewrites = new();

    private static readonly long RecentRewriteTicks = TimeSpan.FromSeconds(10).Ticks;

    private const int MaxRecentRewrites = 4096;

    private TunnelInterfaceSet? _tunnels;
    private bool _ownsTunnels;
    private int _tunnelNoticeLogged;
    private int _impostorDropLogged;

    private readonly HandshakeAssembler _assembler;

    /// <summary>
    /// Held while a packet is taken from the driver and matched with its other half.
    /// </summary>
    /// <remarks>
    /// Several threads read one handle. Without this, the thread holding the second half of
    /// a ClientHello could look for the first before the other thread had put it down.
    /// Rewriting and sending happen outside it.
    /// </remarks>
    private readonly Lock _receiveGate = new();

    private CancellationTokenSource _stopping = new();
    private WinDivertHandle? _tcpHandle;
    private WinDivertHandle? _quicHandle;
    private volatile BypassStrategy _strategy = StrategyLibrary.Default;
    private int _workerCount;
    private int _filterFaulted;
    private volatile bool _disposed;

    public BypassEngine(TargetMatcher matcher, ProcessPortMap? portMap = null, Action<string>? log = null)
    {
        _matcher = matcher;
        _portMap = portMap;
        _log = log;
        _assembler = new HandshakeAssembler(ReleaseHeld);
    }

    public EngineStatistics Stats { get; } = new();

    /// <summary>Replaced by the tests, which run where the driver's helper does not exist.</summary>
    internal ChecksumWriter ChecksumWriter { get; init; } = WinDivertHandle.CalculateChecksums;

    /// <summary>
    /// Which interfaces are booster or VPN tunnels. Created on first start when nobody
    /// supplied one; tests hand in their own.
    /// </summary>
    internal TunnelInterfaceSet? Tunnels
    {
        get => _tunnels;
        set
        {
            _tunnels = value;
            _ownsTunnels = false;
        }
    }

    public bool IsRunning => _tcpHandle?.IsOpen == true;

    /// <summary>
    /// True when the TCP handle is down or any independently managed filter reported a
    /// terminal fault. This includes a QUIC-only failure while TCP remains open.
    /// </summary>
    public bool NeedsRestart => !IsRunning || FilterFaulted;

    internal bool FilterFaulted => Volatile.Read(ref _filterFaulted) != 0;

    /// <summary>The recipe in force. Swapping it is atomic and takes effect on the next connection.</summary>
    public BypassStrategy Strategy
    {
        get => _strategy;
        set => _strategy = value;
    }

    /// <summary>
    /// Drop new QUIC handshakes for protected processes so they fall back to TCP.
    /// </summary>
    /// <remarks>
    /// QUIC hides its ClientHello behind handshake encryption, so the desync tricks
    /// here cannot reach it. Refusing the handshake makes browsers retry over TCP
    /// within a few hundred milliseconds, where the bypass does work. Only Initial
    /// packets are dropped, so QUIC sessions already running are left alone.
    /// </remarks>
    public bool BlockQuicHandshakes { get; set; } = true;

    /// <summary>Raised the first time each hostname is rewritten. Used for the activity list.</summary>
    public event Action<string, string>? HostRewritten;

    /// <summary>
    /// Raised when the engine has let a filter go without having been asked to stop.
    /// </summary>
    /// <remarks>
    /// Traffic is flowing again by the time this fires - releasing the handle is what
    /// makes that true - but it is flowing unprotected, and nothing else in the process
    /// would otherwise know. The service listens for it so a filter that died on its own
    /// is reopened rather than quietly missing for the rest of the session.
    /// </remarks>
    public event Action<string>? Faulted;

    public void Start(int workerCount = 0)
    {
        lock (_lifecycleGate)
        {
            StartCore(workerCount);
        }
    }

    private void StartCore(int workerCount)
    {
        if (IsRunning || _disposed)
        {
            return;
        }

        Interlocked.Exchange(ref _filterFaulted, 0);

        if (_tunnels is null)
        {
            try
            {
                _tunnels = new TunnelInterfaceSet();
                _ownsTunnels = true;
                if (_tunnels.TunnelCount > 0)
                {
                    _log?.Invoke(
                        $"{_tunnels.TunnelCount} booster/VPN tunnel interface(s) found; traffic leaving through them is left untouched.");
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Tunnel adapter detection unavailable: {ex.Message}");
            }
        }

        if (_stopping.IsCancellationRequested)
        {
            _stopping.Dispose();
            _stopping = new CancellationTokenSource();
        }

        // WinDivert rejects an IPv4-only filter clause on machines without IPv4, and
        // some builds are pickier than others about the "ip and" prefix, so fall back.
        var tcpHandle = OpenWithFallback();

        try
        {
            // Deeper queues make bursts (a browser opening thirty connections at once)
            // safe without us having to keep up in real time.
            tcpHandle.SetParam(WinDivertParam.QueueLength, 8192);
            tcpHandle.SetParam(WinDivertParam.QueueTime, 2000);
            tcpHandle.SetParam(WinDivertParam.QueueSize, 16 * 1024 * 1024);
        }
        catch (Exception)
        {
            // A handle nobody reads still takes packets out of the stack. A start that
            // cannot finish must not leave one behind - especially now that a failed
            // start can be retried by the watchdog every few seconds.
            tcpHandle.Dispose();
            throw;
        }

        _tcpHandle = tcpHandle;

        // Opened regardless of the current setting so the toggle takes effect
        // immediately instead of waiting for a restart. With the narrow filter above
        // this costs a handful of packets per new QUIC connection.
        _quicHandle = TryOpenQuicHandle();

        var tcpGroup = new WorkerGroup(tcpHandle, "TCP");
        var threads = workerCount > 0 ? workerCount : Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        _workerCount = threads;
        for (var i = 0; i < threads; i++)
        {
            StartWorker($"DpiBypass.Tcp{i}", () => TcpLoop(tcpHandle), tcpGroup);
        }

        if (_quicHandle is { } quicHandle)
        {
            StartWorker("DpiBypass.Quic", () => QuicLoop(quicHandle), new WorkerGroup(quicHandle, "QUIC"));
        }

        Stats.StartedAt = DateTimeOffset.UtcNow;
        _log?.Invoke($"Engine running with {threads} worker thread(s); strategy '{_strategy.Id}'.");
    }

    /// <summary>
    /// Closes whatever is left of the previous run and opens the driver again.
    /// </summary>
    /// <remarks>
    /// Restarting in place rather than building a replacement engine is deliberate: the
    /// discovery pass, the tuner's leases and the status page all hold this object, and
    /// swapping it out from underneath them would leave each of them pointed at an engine
    /// nobody is running. The counters carry over for the same reason - they describe the
    /// session, not the handle.
    /// </remarks>
    /// <returns>True when the filter is open again.</returns>
    public bool Restart()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                // A shutdown got here first. Reopening the driver now would install a
                // rule with nobody left to close it.
                return false;
            }

            var workers = _workerCount;
            StopCore();
            StartCore(workers);
            return !NeedsRestart;
        }
    }

    private WinDivertHandle? TryOpenQuicHandle()
    {
        foreach (var filter in QuicFilterLadder)
        {
            WinDivertHandle? handle = null;

            try
            {
                handle = WinDivertHandle.Open(filter, WinDivertLayer.Network, 1001, WinDivertFlags.None);
                handle.SetParam(WinDivertParam.QueueLength, 2048);
                return handle;
            }
            catch (WinDivertException ex) when (ex.NativeErrorCode == 87)
            {
                // Opened but rejected on the parameter: abandoning it here would leave
                // the driver diverting QUIC into a queue nobody reads.
                handle?.Dispose();
                _log?.Invoke("QUIC filter rejected by the driver; trying a simpler one.");
            }
            catch (WinDivertException ex)
            {
                handle?.Dispose();
                _log?.Invoke($"QUIC suppression unavailable: {ex.Message}");
                return null;
            }
        }

        _log?.Invoke("QUIC suppression unavailable: no usable filter.");
        return null;
    }

    private WinDivertHandle OpenWithFallback()
    {
        WinDivertException? last = null;

        foreach (var filter in TcpFilterLadder)
        {
            if (!Compiles(filter))
            {
                _log?.Invoke("Filter rejected by the WinDivert parser; trying a simpler fallback.");
                continue;
            }

            try
            {
                var handle = WinDivertHandle.Open(filter, WinDivertLayer.Network, 1000, WinDivertFlags.None);
                _log?.Invoke(filter == HandshakeFilter
                    ? "Kernel filter: handshakes only."
                    : "Kernel filter fallback: all HTTP/HTTPS payload packets.");
                return handle;
            }
            catch (WinDivertException ex) when (ex.NativeErrorCode == 87)
            {
                last = ex;
                _log?.Invoke("Packet filter rejected; trying a simpler fallback.");
            }
        }

        throw last ?? new WinDivertException(87, "No TCP packet filter was accepted by WinDivert.");
    }

    private static bool Compiles(string filter)
    {
        try
        {
            return WinDivertHandle.TryCompileFilter(filter, WinDivertLayer.Network, out _);
        }
        catch (Exception)
        {
            // Older or incomplete DLL payloads may not expose the helper. Let Open
            // produce the authoritative failure instead of blocking startup here.
            return true;
        }
    }

    /// <summary>
    /// One divert handle and the count of threads still reading from it.
    /// </summary>
    /// <remarks>
    /// A diversion handle with nobody receiving from it is worse than no handle at
    /// all: the driver still takes the matched packets out of the network stack,
    /// queues them, and drops them once the queue fills. An unexpectedly dead worker
    /// would therefore black-hole every new connection the filter matches - all HTTP
    /// and HTTPS, or all QUIC - while the UI still reported protection as running.
    /// Counting readers per handle lets the last one out close it, which downgrades
    /// that into traffic flowing unprotected: worse protection, working internet.
    /// </remarks>
    private sealed class WorkerGroup(WinDivertHandle handle, string role)
    {
        public WinDivertHandle Handle { get; } = handle;

        /// <summary>What this filter carries, for the log line and the fault message.</summary>
        public string Role { get; } = role;

        public int Live;

        /// <summary>Replacements started for this filter since the last healthy stretch.</summary>
        public int Restarts;
    }

    private void StartWorker(string name, Action body, WorkerGroup group)
    {
        Interlocked.Increment(ref group.Live);

        var thread = new Thread(() => RunWorker(name, body, group))
        {
            IsBackground = true,
            Name = name,
            // Above normal keeps the desync latency down without starving anything.
            Priority = ThreadPriority.AboveNormal,
        };

        lock (_workerGate)
        {
            // Threads that have already finished are only holding the list open; a
            // filter that has been through a few replacements would otherwise grow it
            // for the life of the process. Started inside the lock so a thread that has
            // been added but not yet started cannot be swept out by the next caller and
            // left running with nobody to join it.
            _workers.RemoveAll(existing => !existing.IsAlive);
            _workers.Add(thread);
            thread.Start();
        }
    }

    /// <summary>
    /// Runs one reader, and makes sure the filter is never left with nobody on it.
    /// </summary>
    /// <remarks>
    /// A reader can come back for two reasons. Either the handle is finished - we shut it
    /// down, or the driver did - and there is nothing to replace; or the thread fell over
    /// on its own, in which case the filter is still diverting into a queue this reader
    /// was draining. The second case used to be the one that hurt: with the last reader
    /// gone the handle was released, protection disappeared, and the only sign of it was
    /// one line in the log. A replacement is started instead, and only a filter that
    /// cannot keep a reader alive is given up on.
    /// </remarks>
    private void RunWorker(string name, Action body, WorkerGroup group)
    {
        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            body();
        }
        catch (Exception ex)
        {
            Stats.AddError();
            _log?.Invoke($"{name} stopped: {ex.Message}");
        }
        finally
        {
            var replaced = TryReplaceWorker(name, body, group, DateTimeOffset.UtcNow - startedAt);

            if (Interlocked.Decrement(ref group.Live) == 0 && !_stopping.IsCancellationRequested && !replaced)
            {
                _log?.Invoke($"{name} was the last reader on its filter; releasing it so traffic flows again.");

                try
                {
                    group.Handle.Dispose();
                }
                catch (Exception)
                {
                    // Already gone; the point was only to stop diverting.
                }

                RaiseFaulted(group.Role);
            }
        }
    }

    /// <summary>Starts a replacement for a reader that came back while its filter is live.</summary>
    private bool TryReplaceWorker(string name, Action body, WorkerGroup group, TimeSpan lifetime)
    {
        if (_stopping.IsCancellationRequested || group.Handle.IsShutdown || !group.Handle.IsOpen)
        {
            return false;
        }

        if (lifetime >= HealthyWorkerLifetime)
        {
            // It did its job for a while before something knocked it over. A budget
            // spent minutes or hours ago says nothing about the filter's health now.
            Interlocked.Exchange(ref group.Restarts, 0);
        }

        if (Interlocked.Increment(ref group.Restarts) > MaxWorkerRestarts)
        {
            _log?.Invoke(
                $"{name} could not be kept alive after {MaxWorkerRestarts} attempts; "
                + "the filter will be released so traffic flows.");
            group.Handle.Shutdown();
            return false;
        }

        // Not a busy loop: whatever knocked the reader over is usually still true for a
        // moment afterwards, and the replacement should not meet it at full speed.
        try
        {
            Thread.Sleep(RestartPause);
        }
        catch (Exception)
        {
            // A thread being torn down; the replacement below is still worth starting.
        }

        if (_stopping.IsCancellationRequested || group.Handle.IsShutdown || !group.Handle.IsOpen)
        {
            return false;
        }

        _log?.Invoke($"{name} came back unexpectedly; starting a replacement reader.");
        StartWorker(name, body, group);
        return true;
    }

    internal void RaiseFaulted(string role)
    {
        Interlocked.Exchange(ref _filterFaulted, 1);

        try
        {
            Faulted?.Invoke(role);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Engine fault observer failed: {ex.Message}");
        }
    }

    private void TcpLoop(WinDivertHandle handle)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxPacket);
        var scratch = ArrayPool<byte>.Shared.Rent(MaxPacket);
        var health = new LoopHealth();

        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                var address = default(WinDivertAddress);
                int length;
                HeldPacket? firstHalf;

                lock (_receiveGate)
                {
                    if (!TryReceive(handle, buffer, health, out length, ref address))
                    {
                        return;
                    }

                    if (length == 0 || TryHoldOrJoin(buffer.AsSpan(0, length), address, out firstHalf))
                    {
                        continue;
                    }
                }

                var packet = buffer.AsSpan(0, length);

                try
                {
                    if (!ProcessTcp(packet, firstHalf, scratch, ref address, handle.Send, handle.Shutdown))
                    {
                        return;
                    }

                    health.Rewrites = 0;
                }
                catch (Exception ex)
                {
                    // Nothing below the planner throws by design, so this is the net for a
                    // packet nobody predicted. The packet is dropped rather than replayed -
                    // segments may already be in the connection's sequence space, and the
                    // sender retransmits what never arrived. Only a filter that cannot get
                    // through a run of them is released.
                    Stats.AddError();
                    health.Rewrites++;

                    if (health.Rewrites > MaxConsecutiveRewriteFailures)
                    {
                        _log?.Invoke(
                            $"Packet rewrite failed {health.Rewrites} times in a row; releasing the filter "
                            + $"so traffic flows: {ex.Message}");
                        handle.Shutdown();
                        return;
                    }

                    _log?.Invoke($"Packet rewrite failed; dropping this packet and carrying on: {ex.Message}");
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    /// <summary>
    /// Reads one packet, absorbing the errors that describe a moment rather than a handle.
    /// </summary>
    /// <returns>False when the reader should stop.</returns>
    private bool TryReceive(
        WinDivertHandle handle,
        byte[] buffer,
        LoopHealth health,
        out int length,
        ref WinDivertAddress address)
    {
        length = 0;

        try
        {
            if (!handle.Receive(buffer.AsSpan(0, MaxPacket), out length, ref address))
            {
                return false;
            }

            health.Receives = 0;
            return true;
        }
        catch (WinDivertException ex)
        {
            Stats.AddError();
            health.Receives++;

            if (health.Receives > MaxConsecutiveReceiveFailures)
            {
                _log?.Invoke(
                    $"WinDivert refused {health.Receives} reads in a row ({ex.NativeErrorCode}); "
                    + "releasing the filter so traffic flows.");
                handle.Shutdown();
                return false;
            }

            _log?.Invoke($"WinDivert read failed ({ex.NativeErrorCode}); retrying.");
            return true;
        }
    }

    /// <summary>
    /// Re-injects a packet the engine is not rewriting.
    /// </summary>
    /// <remarks>
    /// A packet captured by a non-sniffing handle is blocked until it is re-injected.
    /// If re-injection fails, leaving the handle active silently drops this packet and
    /// can drop every retransmission after it. Releasing the handle fails open so the
    /// next retransmission remains on Windows' normal kernel path.
    /// </remarks>
    /// <returns>False when the reader should stop.</returns>
    private bool Forward(WinDivertHandle handle, ReadOnlySpan<byte> packet, ref WinDivertAddress address)
        => ForwardPacket(packet, ref address, handle.Send, handle.Shutdown);

    /// <summary>
    /// Re-injects one unchanged packet through an injectable boundary so the success and
    /// fail-open contracts can be verified without loading the kernel driver.
    /// </summary>
    internal bool ForwardPacket(
        ReadOnlySpan<byte> packet,
        ref WinDivertAddress address,
        PacketSender send,
        Action shutdown)
    {
        if (send(packet, ref address, out var error))
        {
            return true;
        }

        Stats.AddError();

        if (address.Impostor)
        {
            // Another packet driver (a game booster, a VPN client) injected this packet
            // before we saw it. WinDivert refuses to re-inject such a packet when it is
            // looping between drivers (ERROR_HOST_UNREACHABLE once its TTL runs out), and
            // dropping it is exactly what breaks the loop. Releasing the whole filter
            // instead used to take protection down - and with it Discord - every few
            // seconds for as long as the booster ran.
            if (Interlocked.Exchange(ref _impostorDropLogged, 1) == 0)
            {
                _log?.Invoke(
                    $"WinDivert refused a packet another driver injected ({DescribeSendFailure(packet, error, address)}); "
                    + "dropping that packet and keeping the filter.");
            }

            return true;
        }

        _log?.Invoke(
            $"WinDivert refused a pass-through packet ({DescribeSendFailure(packet, error, address)}); "
            + "releasing the filter so retransmission uses the normal kernel path.");

        shutdown();
        return false;
    }

    /// <summary>Builds a low-noise failure description without addresses, hosts, or payload bytes.</summary>
    internal static string DescribeSendFailure(
        ReadOnlySpan<byte> packet,
        int error,
        in WinDivertAddress address)
    {
        var protocol = "unknown";
        var sourcePort = 0;
        var destinationPort = 0;
        var isIPv6 = address.IPv6;

        var tcp = TcpIpPacket.Parse(packet);
        if (tcp.IsValid)
        {
            protocol = "tcp";
            sourcePort = tcp.SourcePort;
            destinationPort = tcp.DestinationPort;
            isIPv6 = tcp.IsIPv6;
        }
        else if (TcpIpPacket.TryLocateTransport(
                     packet,
                     TcpIpPacket.ProtocolUdp,
                     out var packetIsIPv6,
                     out var udpOffset,
                     out var usableLength)
                 && udpOffset + 8 <= usableLength)
        {
            protocol = "udp";
            sourcePort = BinaryPrimitives.ReadUInt16BigEndian(packet[udpOffset..]);
            destinationPort = BinaryPrimitives.ReadUInt16BigEndian(packet[(udpOffset + 2)..]);
            isIPv6 = packetIsIPv6;
        }

        return $"path=pass-through, protocol={protocol}, family={(isIPv6 ? "IPv6" : "IPv4")}, "
            + $"localPort={sourcePort}, remotePort={destinationPort}, error={error}, "
            + $"layer={address.Layer}, event={address.Event}, "
            + $"flags=sniffed:{address.Sniffed},outbound:{address.Outbound},loopback:{address.Loopback},impostor:{address.Impostor},"
            + $"ipChecksum:{address.IPChecksum},tcpChecksum:{address.TCPChecksum},udpChecksum:{address.UDPChecksum}, "
            + $"interface={address.IfIdx}/{address.SubIfIdx}";
    }

    /// <summary>Consecutive failure counts for one reader. Never shared between threads.</summary>
    private sealed class LoopHealth
    {
        public int Receives;

        public int Rewrites;
    }

    /// <summary>
    /// Matches a packet with the other half of its ClientHello.
    /// </summary>
    /// <param name="firstHalf">The packet this one completes, when there is one.</param>
    /// <returns>True when the packet was put aside to wait and there is nothing to do yet.</returns>
    internal bool TryHoldOrJoin(ReadOnlySpan<byte> packet, in WinDivertAddress address, out HeldPacket? firstHalf)
    {
        var parsed = TcpIpPacket.Parse(packet);
        firstHalf = _assembler.TakeFirstHalf(parsed, packet);

        return firstHalf is null
            && HandshakeAssembler.IsIncomplete(parsed, packet)
            && !_strategy.IsPassthrough
            && !LeavesThroughTunnel(address.IfIdx)
            // Our own first segment, handed back by a booster's driver.
            && !(address.Impostor && WasRecentlyRewritten(parsed.SourcePort, parsed.DestinationPort))
            && _assembler.TryHold(parsed, packet, address);
    }

    /// <summary>Rewrites one packet, or both halves of a ClientHello, or passes them on as they came.</summary>
    /// <returns>False when the reader should stop.</returns>
    internal bool ProcessTcp(
        Span<byte> packet,
        HeldPacket? firstHalf,
        byte[] scratch,
        ref WinDivertAddress address,
        PacketSender send,
        Action shutdown)
    {
        if (firstHalf is null)
        {
            return TryRewrite(packet, MaxSegmentFor(packet), scratch, address, send)
                || ForwardPacket(packet, ref address, send, shutdown);
        }

        var joined = HandshakeAssembler.Join(firstHalf, TcpIpPacket.Parse(packet), packet);
        return TryRewrite(joined, MaxSegmentFor(firstHalf.Bytes), scratch, firstHalf.Address, send)
            || (ForwardPacket(firstHalf.Bytes, ref firstHalf.Address, send, shutdown)
                && ForwardPacket(packet, ref address, send, shutdown));
    }

    /// <summary>
    /// How much payload a packet may carry on this connection, judged by one Windows built.
    /// </summary>
    /// <remarks>
    /// With large send offload Windows hands over one big packet and leaves the cutting to
    /// the network card. What it would have cut to is not visible from here, so a size that
    /// fits every ordinary line is used. A short packet with PSH set ended where the
    /// program stopped writing, not where the line did, so it must not dictate the size.
    /// </remarks>
    private static int MaxSegmentFor(ReadOnlySpan<byte> packet)
    {
        var parsed = TcpIpPacket.Parse(packet);
        return parsed.PayloadLength > LargestPayload ? SafePayload
            : parsed.Flags.HasFlag(TcpFlags.Psh) ? Math.Max(parsed.PayloadLength, SmallestPayload)
            : parsed.PayloadLength;
    }

    /// <summary>Sends a first half whose second half never came. Runs on a timer thread.</summary>
    private void ReleaseHeld(HeldPacket held)
    {
        try
        {
            if (_tcpHandle is { } handle)
            {
                ProcessTcp(held.Bytes, null, new byte[MaxPacket], ref held.Address, handle.Send, handle.Shutdown);
            }
        }
        catch (Exception ex)
        {
            // Nobody above to catch it, and Windows sends the packet again on its own.
            Stats.AddError();
            _log?.Invoke($"Could not release a held handshake: {ex.Message}");
        }
    }

    /// <summary>Returns true when the packet was replaced (and must not be forwarded as-is).</summary>
    private bool TryRewrite(
        ReadOnlySpan<byte> packet,
        int maxSegment,
        byte[] scratch,
        in WinDivertAddress address,
        PacketSender send)
    {
        // Leaving through a booster or VPN tunnel: the operator's inspector never sees
        // inside it, and decoys tuned for the real line can reach the server through it.
        if (LeavesThroughTunnel(address.IfIdx))
        {
            return false;
        }

        var decision = ClassifyTcpHandshake(packet);
        if (!decision.IsHandshake)
        {
            // Mid-stream data. Not interesting, and not counted, so the numbers on
            // the status page mean "handshakes seen" rather than "packets seen".
            return false;
        }

        Stats.AddInspected();

        if (!decision.ShouldProtect)
        {
            Stats.AddPassedThrough();
            return false;
        }

        var parsed = decision.Packet;

        // Another driver injected this one. Rewrite it the first time - that is a
        // booster passing Discord's handshake along, and it still has to get past the
        // inspector - but never twice in a row for the same connection, or our own
        // segments would be split again each time the booster hands them back.
        if (address.Impostor && WasRecentlyRewritten(parsed.SourcePort, parsed.DestinationPort))
        {
            Stats.AddPassedThrough();
            return false;
        }

        var payload = packet.Slice(parsed.PayloadOffset, parsed.PayloadLength);
        var isTls = decision.IsTls;
        var hostName = decision.HostName;

        var strategy = _strategy;
        if (strategy.IsPassthrough)
        {
            Stats.AddPassedThrough();
            return false;
        }

        DesyncPlan plan;
        try
        {
            plan = DesyncPlanner.Plan(strategy, payload, isTls, hostName, maxSegment);
        }
        catch (Exception ex)
        {
            // Nothing has been injected yet, so the safe answer is the one the user would
            // get with the app uninstalled: let the original packet through untouched.
            Stats.AddError();
            _log?.Invoke($"Could not plan a rewrite for '{hostName ?? "?"}'; passing the handshake through: {ex.Message}");
            return false;
        }

        if (plan.IsNoOp)
        {
            Stats.AddPassedThrough();
            return false;
        }

        var outcome = HandshakeSender.Send(plan, parsed, packet, scratch, address, send, ChecksumWriter);
        for (var i = 0; i < outcome.Errors; i++)
        {
            Stats.AddError();
        }

        if (outcome.NothingSent)
        {
            // Let the original through so the user is never worse off than with the app
            // uninstalled.
            if (outcome.Errors == 0)
            {
                Stats.AddError();
            }

            return false;
        }

        RememberRewrite(parsed.SourcePort, parsed.DestinationPort);

        if (!outcome.Complete)
        {
            // Some of the bytes are already on the wire. Re-sending the whole original
            // would create overlap and duplicates, so the damage stays with this connection
            // and the rest of the engine carries on.
            if (outcome.Errors == 0)
            {
                Stats.AddError();
            }

            return true;
        }

        Stats.AddRewritten();
        Stats.AddSegments(outcome.Sent);
        Stats.AddDecoys(outcome.Decoys);

        if (hostName is not null && Stats.LastHost != hostName)
        {
            Stats.LastHost = hostName;
            try
            {
                HostRewritten?.Invoke(hostName, strategy.Id);
            }
            catch (Exception ex)
            {
                Stats.AddError();
                _log?.Invoke($"Host rewrite observer failed: {ex.Message}");
            }
        }

        return true;
    }

    /// <summary>
    /// The TTL to write on a low-TTL decoy so it expires where the strategy meant it to.
    /// </summary>
    /// <remarks>
    /// A handshake a game booster's driver (ExitLag, GearUP…) passed on reaches us as a
    /// WinDivert impostor, and every segment built from it is sent with that flag kept -
    /// which is what lets WinDivert break a loop between the two drivers. The price is
    /// that WinDivert takes one off the TTL of each impostor it injects. For the real
    /// segments that is invisible, but a decoy is tuned to die at a particular hop: one
    /// hop short and it never reaches the inspector, so the fake-packet recipes quietly
    /// stopped working for Discord the moment a booster was switched on. One is added
    /// back to cancel the driver's decrement.
    /// </remarks>
    internal static byte DecoyTimeToLive(byte timeToLive, bool impostor)
        => impostor ? (byte)Math.Min(255, timeToLive + 1) : timeToLive;

    /// <summary>True when a packet on <paramref name="interfaceIndex"/> leaves through a booster or VPN tunnel.</summary>
    internal bool LeavesThroughTunnel(uint interfaceIndex)
    {
        if (_tunnels is not { } tunnels || !tunnels.IsTunnel(interfaceIndex))
        {
            return false;
        }

        if (Interlocked.Exchange(ref _tunnelNoticeLogged, 1) == 0)
        {
            _log?.Invoke(
                $"Traffic is leaving through a booster/VPN tunnel (interface {interfaceIndex}); "
                + "handshakes on it are passed through untouched.");
        }

        return true;
    }

    private static uint FlowKey(ushort sourcePort, ushort destinationPort)
        => ((uint)sourcePort << 16) | destinationPort;

    internal void RememberRewrite(ushort sourcePort, ushort destinationPort)
    {
        var now = DateTime.UtcNow.Ticks;
        if (_recentRewrites.Count >= MaxRecentRewrites)
        {
            foreach (var (key, at) in _recentRewrites)
            {
                if (now - at >= RecentRewriteTicks)
                {
                    _recentRewrites.TryRemove(key, out _);
                }
            }

            if (_recentRewrites.Count >= MaxRecentRewrites)
            {
                _recentRewrites.Clear();
            }
        }

        _recentRewrites[FlowKey(sourcePort, destinationPort)] = now;
    }

    internal bool WasRecentlyRewritten(ushort sourcePort, ushort destinationPort)
        => _recentRewrites.TryGetValue(FlowKey(sourcePort, destinationPort), out var at)
            && DateTime.UtcNow.Ticks - at < RecentRewriteTicks;

    /// <summary>
    /// Parses the first TCP data packet and applies the configured scope. The result is
    /// side-effect free so non-target pass-through can be verified without a driver.
    /// </summary>
    internal TcpHandshakeDecision ClassifyTcpHandshake(ReadOnlySpan<byte> packet)
    {
        var parsed = TcpIpPacket.Parse(packet);
        if (!parsed.IsValid || parsed.PayloadLength <= 0)
        {
            return default;
        }

        var payload = packet.Slice(parsed.PayloadOffset, parsed.PayloadLength);
        var isTls = parsed.DestinationPort == 443 && TlsClientHello.IsClientHello(payload);
        var isHttp = parsed.DestinationPort == 80 && HttpRequestHead.IsRequest(payload);
        if (!isTls && !isHttp)
        {
            return new TcpHandshakeDecision(parsed, false, false, null, false);
        }

        string? hostName = null;
        if (isTls)
        {
            if (TlsClientHello.TryParse(payload, out var hello))
            {
                hostName = hello.ServerName;
            }
        }
        else if (HttpRequestHead.TryParse(payload, out var head))
        {
            hostName = head.Host;
        }

        var imagePath = _portMap?.GetImagePath(parsed.SourcePort);
        var shouldProtect = _matcher.ShouldProtect(hostName, imagePath, parsed.SourcePort);
        return new TcpHandshakeDecision(parsed, true, isTls, hostName, shouldProtect);
    }

    private void QuicLoop(WinDivertHandle handle)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxPacket);
        var health = new LoopHealth();

        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                var address = default(WinDivertAddress);
                if (!TryReceive(handle, buffer, health, out var length, ref address))
                {
                    return;
                }

                if (length == 0)
                {
                    continue;
                }

                var packet = buffer.AsSpan(0, length);

                if (address.Impostor || LeavesThroughTunnel(address.IfIdx) || !ShouldDropQuic(packet))
                {
                    if (!Forward(handle, packet, ref address))
                    {
                        return;
                    }

                    continue;
                }

                Stats.AddQuicBlocked();
                // Dropped by simply not forwarding it.
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal bool ShouldDropQuic(ReadOnlySpan<byte> packet)
    {
        if (!BlockQuicHandshakes)
        {
            return false;
        }

        if (!TcpIpPacket.TryLocateTransport(
                packet,
                TcpIpPacket.ProtocolUdp,
                out _,
                out var udpOffset,
                out var usableLength)
            || udpOffset + 8 > usableLength)
        {
            return false;
        }

        var udpLength = (packet[udpOffset + 4] << 8) | packet[udpOffset + 5];
        if (udpLength < 8 || udpOffset + udpLength > usableLength)
        {
            return false;
        }

        var udpPayload = packet.Slice(udpOffset + 8, udpLength - 8);
        if (!QuicPacket.IsInitial(udpPayload))
        {
            return false;
        }

        var sourcePort = (ushort)((packet[udpOffset] << 8) | packet[udpOffset + 1]);
        var imagePath = _portMap?.GetImagePath(sourcePort);

        // The hostname is inside the encrypted handshake, so the decision can only be
        // made on the owning process. In system-wide mode that means leaving QUIC
        // alone - dropping every handshake on the box would be a bad trade.
        return _matcher.Scope switch
        {
            ProtectionScope.DiscordOnly => TargetMatcher.IsDiscord(imagePath),
            ProtectionScope.DiscordAndBrowsers => TargetMatcher.IsDiscord(imagePath) || TargetMatcher.IsBrowser(imagePath),
            _ => false,
        };
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            StopCore();
        }
    }

    private void StopCore()
    {
        Thread[] workers;
        lock (_workerGate)
        {
            workers = [.. _workers];
            _workers.Clear();
        }

        // A filter that released itself leaves a disposed handle in the field and no live
        // readers, and that state still has to be cleaned up before the engine can be
        // opened again - so "nothing to do" is decided on what is actually here, not on
        // whether the handle happens to be open.
        if (_tcpHandle is null && _quicHandle is null && workers.Length == 0)
        {
            return;
        }

        _stopping.Cancel();
        // While the handle can still send.
        _assembler.ReleaseAll();
        _tcpHandle?.Shutdown();
        _quicHandle?.Shutdown();

        foreach (var worker in workers)
        {
            worker.Join(TimeSpan.FromSeconds(2));
        }

        // A replacement started while the shutdown was in flight is joined too: leaving
        // one behind would mean the next start opens a second handle at the same priority
        // with the previous reader still on the old one.
        lock (_workerGate)
        {
            workers = [.. _workers];
            _workers.Clear();
        }

        foreach (var worker in workers)
        {
            worker.Join(TimeSpan.FromSeconds(2));
        }

        _tcpHandle?.Dispose();
        _tcpHandle = null;
        _quicHandle?.Dispose();
        _quicHandle = null;
        Stats.StartedAt = null;
        _log?.Invoke("Engine stopped.");
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            _disposed = true;
            StopCore();
            _stopping.Dispose();
            if (_ownsTunnels)
            {
                _tunnels?.Dispose();
            }
        }
    }
}
