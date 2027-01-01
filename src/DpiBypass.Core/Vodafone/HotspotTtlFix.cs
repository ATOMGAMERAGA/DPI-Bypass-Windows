using System.Buffers;
using System.Buffers.Binary;
using DpiBypass.Core.Interop;

namespace DpiBypass.Core.Vodafone;

/// <summary>
/// The TTL rewrite behind Vodafone Sınırsız Modu, as something that can be swapped out.
/// </summary>
/// <remarks>
/// An interface because <see cref="HotspotTtlFix"/> needs the WinDivert driver and
/// administrator rights, and the service's decision about <i>when</i> to install the rule
/// is worth testing on its own - on a build machine that has neither.
/// </remarks>
public interface IHotspotTtlFix : IDisposable
{
    /// <summary>Whether a rule is installed right now.</summary>
    bool IsActive { get; }

    /// <summary>The adapter the rule is scoped to, or 0.</summary>
    int InterfaceIndex { get; }

    TtlFixSettings Settings { get; }

    /// <summary>Packets whose TTL was actually rewritten.</summary>
    long RewrittenPackets { get; }

    long DroppedIPv6Packets { get; }

    /// <summary>Outbound IPv6 packets forwarded because dropping them breaks the link.</summary>
    long ForwardedIPv6Packets { get; }

    void Apply(int interfaceIndex, TtlFixSettings settings);

    void Clear();
}

/// <summary>
/// Rewrites the TTL of packets leaving one adapter, so a tethered connection is
/// not counted against a separate hotspot allowance.
/// </summary>
/// <remarks>
/// <para>
/// Operators spot tethering from the TTL: traffic the phone itself originates
/// arrives with 64, while a packet from a laptop has been routed once by the phone
/// and arrives with 63. Sending at <see cref="TtlFixSettings.TimeToLive"/> (65 by
/// default) means the phone's decrement leaves exactly 64 on the wire. This is the
/// Windows counterpart of the Linux build's <c>dpibypass/vodafone.py</c>, which does
/// the same arithmetic in an nftables postrouting chain.
/// </para>
/// <para>
/// <b>The guard is the important part.</b> The desync strategies deliberately emit
/// decoy packets with a TTL of 3-8 so that an inspector sees them but the server
/// never does - that expiry <i>is</i> the mechanism. Rewriting those would silently
/// break every fake-packet recipe in the library. So only packets already above
/// <see cref="TtlFixSettings.Guard"/> are touched, both in the kernel filter and
/// again in the loop, and a test pins the guard above the highest TTL any strategy
/// uses.
/// </para>
/// <para>
/// The rule is scoped to a single adapter index. Moving to home Wi-Fi therefore
/// stops it by itself rather than quietly rewriting TTLs on a network where it
/// makes no sense.
/// </para>
/// <para>
/// <see cref="TtlFixSettings.DropIPv6"/> additionally drops outbound IPv6, but not
/// indiscriminately: <see cref="HotspotIpv6Policy"/> keeps the packets whose loss would
/// break the connection instead of disguising it - neighbour discovery and the rest of
/// the link-scoped plumbing, and name resolution. Dropping those was how the mode could
/// leave a machine with working IPv4 and no DNS at all.
/// </para>
/// </remarks>
public sealed class HotspotTtlFix : IHotspotTtlFix
{
    private const int MaxPacket = 65535;

    /// <summary>Below the engine's handles, so this sees the final form of every packet.</summary>
    private const short FilterPriority = 500;

    private readonly Action<string>? _log;
    private readonly Lock _gate = new();

    private WinDivertHandle? _handle;
    private CancellationTokenSource _stopping = new();
    private Thread? _worker;

    /// <summary>
    /// The packet counters, pinned because the native loop writes them directly.
    /// </summary>
    private readonly long[] _counters = GC.AllocateArray<long>(NativeTtlLoop.CounterSlots, pinned: true);

    private int _checksumFailureLogged;

    /// <summary>One bit per handshake kind already reported: 1 login, 2 transfer.</summary>
    private int _minecraftSplitLogged;
    private int _minecraftSplitFailureLogged;

    private volatile bool _nativeFaulted;

    /// <summary>Off only in the test that compares the two loops on the real driver.</summary>
    internal bool UseNativeLoop { get; init; } = true;

    /// <summary>Reads the native loop has made; fewer than the packets when they come in bulk.</summary>
    internal long NativeBatches => Interlocked.Read(ref _counters[NativeTtlLoop.Batches]);

    private readonly NativeHopLimit _native;

    /// <summary>Only ever touched by the worker, and reset before a new one starts.</summary>
    private readonly HopLimitDriftDetector _drift = new(DateTime.UtcNow.Ticks);

    public HotspotTtlFix(Action<string>? log = null, NativeHopLimit? native = null)
    {
        _log = log;
        _native = native ?? new NativeHopLimit(log: log);
    }

    public bool IsActive { get; private set; }

    public int InterfaceIndex { get; private set; }

    public TtlFixSettings Settings { get; private set; } = TtlFixSettings.Default;

    /// <summary>Packets whose TTL we actually rewrote. Proof the rule is doing something.</summary>
    public long RewrittenPackets => Interlocked.Read(ref _counters[NativeTtlLoop.Rewritten]);

    public long DroppedIPv6Packets => Interlocked.Read(ref _counters[NativeTtlLoop.IPv6Dropped]);

    /// <summary>
    /// Outbound IPv6 packets the drop deliberately let through.
    /// </summary>
    /// <remarks>
    /// Neighbour discovery, the rest of the link-scoped plumbing, and name resolution.
    /// See <see cref="HotspotIpv6Policy"/> for why each is forwarded; the count is here so
    /// the card can show that the exemption is doing something rather than leaving the
    /// user to infer it from DNS having stopped failing.
    /// </remarks>
    public long ForwardedIPv6Packets => Interlocked.Read(ref _counters[NativeTtlLoop.IPv6Forwarded]);

    /// <summary>
    /// Packets put back the way they arrived because the checksum could not be redone.
    /// </summary>
    /// <remarks>
    /// Rewriting the TTL invalidates the IPv4 header checksum, and a packet whose
    /// checksum was not recomputed is one the next hop discards - so a failure here would
    /// stall the connection rather than merely leave it recognisable. Those packets go
    /// out unmodified instead, which costs the feature and not the link.
    /// </remarks>
    public long ChecksumFailures => Interlocked.Read(ref _counters[NativeTtlLoop.ChecksumFailures]);

    /// <summary>
    /// Starts rewriting on one adapter, replacing any rule already in place.
    /// </summary>
    /// <exception cref="TtlFixException">The driver refused the filter.</exception>
    public void Apply(int interfaceIndex, TtlFixSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();

        if (interfaceIndex <= 0)
        {
            throw new TtlFixException("Ağ bağdaştırıcısı belirlenemedi; şu anda bir ağa bağlı değilsin.");
        }

        lock (_gate)
        {
            Clear();

            try
            {
                _handle = OpenFilter(interfaceIndex, settings);
            }
            catch (WinDivertException ex)
            {
                throw new TtlFixException(UserMessages.For(ex), ex);
            }
            catch (Exception ex) when (ex is DllNotFoundException
                or EntryPointNotFoundException
                or BadImageFormatException)
            {
                // The driver payload is fetched by the build pipeline rather than carried
                // in the repository, so a developer build - and a damaged install - reach
                // this instead of a Win32 error. It is the feature failing to start, not
                // the process failing, so it leaves as the same exception as any other
                // refusal to install the rule.
                throw new TtlFixException(
                    UserMessages.For(ex),
                    ex);
            }

            // Everything this computer sends passes here. A full queue drops packets, and
            // the default of 4 MB is a few dozen milliseconds of a fast upload.
            _handle.SetParam(WinDivertParam.QueueLength, 16384);
            _handle.SetParam(WinDivertParam.QueueTime, 2000);
            _handle.SetParam(WinDivertParam.QueueSize, 32 * 1024 * 1024);

            _stopping = new CancellationTokenSource();
            Settings = settings;
            InterfaceIndex = interfaceIndex;
            IsActive = true;


            Array.Clear(_counters);
            Interlocked.Exchange(ref _checksumFailureLogged, 0);
            Interlocked.Exchange(ref _minecraftSplitLogged, 0);
            Interlocked.Exchange(ref _minecraftSplitFailureLogged, 0);
            _drift.Reset(DateTime.UtcNow.Ticks);

            // Handed over rather than read from the fields later, so the worker stays
            // pinned to the rule and the stop signal it was started for even once
            // Clear() has replaced both.
            var handle = _handle;
            var stopping = _stopping.Token;

            var problem = "it is switched off or failed earlier";
            var native = _nativeFaulted || !UseNativeLoop ? null : NativeTtlLoop.TryGet(out problem);
            if (native is null)
            {
                _log?.Invoke($"Native packet path unavailable, using the built-in one: {problem}");
            }

            _worker = new Thread(() => Work(native, handle, settings, stopping))
            {
                IsBackground = true,
                Name = "DpiBypass.TtlFix",
                Priority = ThreadPriority.AboveNormal,
            };

            _worker.Start();

            // Hand the TTL to the network stack as well. Once it takes, ordinary packets
            // already leave at the right value and the filter above stops diverting them -
            // which is what keeps ExitLag's WFP routing (and every game's latency) intact.
            _ = _native.Set(interfaceIndex, settings.TimeToLive);

            _log?.Invoke($"Hotspot TTL fix active on adapter {interfaceIndex} (ttl={settings.TimeToLive}, guard={settings.Guard}).");
        }
    }

    /// <summary>
    /// Opens the rule, falling back to the TTL-only filter on a driver build that rejects
    /// payload indexing - which costs the Minecraft clause and nothing else.
    /// </summary>
    private WinDivertHandle OpenFilter(int interfaceIndex, TtlFixSettings settings)
    {
        string[] filters =
        [
            BuildFilter(interfaceIndex, settings),
            BuildFilter(interfaceIndex, settings, includeMinecraft: false),
        ];

        for (var i = 0; ; i++)
        {
            try
            {
                return WinDivertHandle.Open(filters[i], WinDivertLayer.Network, FilterPriority, WinDivertFlags.None);
            }
            catch (WinDivertException ex) when (ex.NativeErrorCode == 87 && i + 1 < filters.Length)
            {
                _log?.Invoke("TTL filter with the Minecraft clause was rejected; using the TTL-only filter.");
            }
        }
    }

    /// <summary>Removes the rule. Safe to call when nothing is active.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_handle is null)
            {
                IsActive = false;
                _ = _native.Clear();
                return;
            }

            _stopping.Cancel();
            Interlocked.Exchange(ref _counters[NativeTtlLoop.Stop], 1);
            _handle.Shutdown();

            try
            {
                _worker?.Join(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
                // Coming down anyway.
            }

            _worker = null;
            _handle.Dispose();
            _handle = null;
            _stopping.Dispose();
            _stopping = new CancellationTokenSource();

            IsActive = false;
            InterfaceIndex = 0;
            _ = _native.Clear();
            _log?.Invoke("Hotspot TTL fix removed.");
        }
    }

    /// <summary>
    /// The kernel filter. Doing the guard here as well as in the loop means the
    /// low-TTL decoy packets are never even copied to user mode.
    /// </summary>
    internal static string BuildFilter(int interfaceIndex, TtlFixSettings settings, bool includeMinecraft = true)
    {
        // Packets already carrying the value are left on the kernel path. With the
        // adapter's own hop limit set (NativeHopLimit) that is nearly every packet, so
        // game traffic - and a game booster's WFP routing of it - is never diverted.
        var ipv4 = $"(ip and ip.TTL >= {settings.Guard} and ip.TTL != {settings.TimeToLive})";

        // Tethering hands the laptop its own global IPv6 address, so the operator can
        // see two distinct sources from one subscriber no matter what the hop limit
        // says. Dropping outbound IPv6 on this adapter closes that hole and, unlike
        // unbinding the protocol, leaves nothing behind when the rule goes away.
        //
        // Every outbound IPv6 packet is matched, not only the ones above the guard,
        // because which of them may be dropped is not something a hop limit answers:
        // HotspotIpv6Policy decides that per packet in the loop, and a neighbour
        // solicitation or a DNS query has to reach that decision to be let through.
        var ipv6 = settings.DropIPv6
            ? "ipv6"
            : $"(ipv6 and ipv6.HopLimit >= {settings.Guard} and ipv6.HopLimit != {settings.TimeToLive})";

        // A Minecraft Java join handshake still has to be segmented when its TTL is
        // already right. Its first frame is a VarInt length then packet id 0, so the
        // id sits at payload[1] (or [2] for a long frame); only small, ACK-carrying
        // first segments are taken, and everything else in this clause is forwarded.
        //
        // The length byte(s) are pinned too, to the range MinecraftHandshakeSplit
        // accepts (7-1030), and so is the first byte of the protocol version, which is
        // never zero. "A zero at byte 1 or 2" alone matched most length-prefixed binary
        // protocols - SMB, every big-endian length header - and each of those packets
        // took a user-mode round trip and came back re-injected by another driver,
        // which is the very thing a game booster's routing does not survive.
        var minecraftFrame =
            "((tcp.Payload[0] >= 7 and tcp.Payload[0] <= 127 and tcp.Payload[1] == 0 and tcp.Payload[2] != 0)"
            + " or (tcp.Payload[0] >= 128 and tcp.Payload[1] >= 1 and tcp.Payload[1] <= 8"
            + " and tcp.Payload[2] == 0 and tcp.Payload[3] != 0))";
        var minecraft = "(tcp and tcp.Ack and !tcp.Syn and !tcp.Fin and !tcp.Rst "
            + "and tcp.DstPort != 443 and tcp.DstPort != 80 "
            + "and tcp.PayloadLength >= 8 and tcp.PayloadLength <= 1100 "
            + $"and {minecraftFrame})";

        return includeMinecraft
            ? $"outbound and ifIdx == {interfaceIndex} and ({ipv4} or {ipv6} or {minecraft})"
            : $"outbound and ifIdx == {interfaceIndex} and ({ipv4} or {ipv6})";
    }

    /// <summary>Moves packets until the rule is removed, and takes it down if that ends early.</summary>
    private void Work(NativeTtlLoop? native, WinDivertHandle handle, TtlFixSettings settings, CancellationToken stopping)
    {
        try
        {
            if (native is null)
            {
                Loop(handle, stopping);
            }
            else if (native.Run(handle.DangerousGetHandle(), settings, _counters, OnNativeEvent) is var result
                && !stopping.IsCancellationRequested)
            {
                // Negative is a fault of the library rather than of the driver, and the
                // next rule should not be handed to it again.
                _nativeFaulted |= result < 0;
                _log?.Invoke($"TTL fix worker stopped: the native loop returned {result}.");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"TTL fix worker stopped: {ex.Message}");
        }
        finally
        {
            if (!stopping.IsCancellationRequested)
            {
                // The kernel rule outlives the worker: WinDivert keeps diverting matched
                // packets into a queue nobody drains and the driver drops them once it
                // fills, which black-holes the adapter while IsActive still claims all is
                // well. Clear() joins this very thread, so it has to run somewhere else.
                _log?.Invoke("Removing the TTL rule so the adapter is not left black-holed.");

                // Task.Run, not QueueUserWorkItem: an exception escaping a work item
                // is unhandled on a thread pool thread and ends the process, and the
                // teardown below touches a cancellation source a concurrent stop may
                // already have disposed. A faulted task is merely observed and logged.
                _ = Task.Run(() => TearDownAfterFailure(handle))
                    .ContinueWith(
                        t => _log?.Invoke($"TTL rule teardown failed: {t.Exception?.GetBaseException().Message}"),
                        TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }

    private void OnNativeEvent(NativeTtlEvent kind)
    {
        switch (kind)
        {
            case NativeTtlEvent.Drift:
                ReassertAfterDrift();
                break;
            case NativeTtlEvent.LoginSplit:
            case NativeTtlEvent.TransferSplit:
                NoteMinecraftSplit(kind == NativeTtlEvent.TransferSplit);
                break;
            case NativeTtlEvent.SplitFailed:
                NoteMinecraftSplitFailure();
                break;
            case NativeTtlEvent.ChecksumFailed:
                NoteChecksumFailure();
                break;
        }
    }

    private void ReassertAfterDrift()
    {
        // Every ordinary packet passes the filter there; that is how it is meant to work.
        if (!_native.ChangesAdapters) return;

        _log?.Invoke("Vodafone: ordinary packets are leaving at the wrong TTL again; "
            + "re-applying the adapter's hop limit.");
        _ = _native.Reassert();
    }

    private void NoteChecksumFailure()
    {
        if (Interlocked.Exchange(ref _checksumFailureLogged, 1) == 0)
        {
            _log?.Invoke("TTL fix: checksum could not be recalculated; "
                + "affected packets are forwarded unmodified.");
        }
    }

    /// <summary>
    /// Once per kind. A server that moves the player between lobbies does this over and
    /// over, and the transfer line is what shows that step is being handled rather than
    /// only the first login.
    /// </summary>
    private void NoteMinecraftSplit(bool transfer)
    {
        var kind = transfer ? 2 : 1;
        if ((Interlocked.Or(ref _minecraftSplitLogged, kind) & kind) == 0)
        {
            _log?.Invoke($"Vodafone: Minecraft Java {(transfer ? "transfer" : "login")} "
                + "handshake segmented (4-byte prefix).");
        }
    }

    private void NoteMinecraftSplitFailure()
    {
        if (Interlocked.Exchange(ref _minecraftSplitFailureLogged, 1) == 0)
        {
            _log?.Invoke("Vodafone: Minecraft segmentation failed; forwarding the original packet.");
        }
    }

    /// <summary>The managed loop, for when the native library is not there to run.</summary>
    private void Loop(WinDivertHandle handle, CancellationToken stopping)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxPacket);

        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var address = default(WinDivertAddress);
                if (!handle.Receive(buffer.AsSpan(0, MaxPacket), out var length, ref address))
                {
                    if (!stopping.IsCancellationRequested)
                    {
                        _log?.Invoke("TTL fix worker stopped: the driver closed the handle.");
                    }

                    return;
                }

                if (length == 0)
                {
                    continue;
                }

                var packet = buffer.AsSpan(0, length);

                // TryFix counts what it drops and what it deliberately forwards; here a
                // false simply means the packet is not to be sent.
                if (!TryFix(packet, out var change, address.Impostor))
                {
                    continue;
                }

                if (change is { } rewrite)
                {
                    if (RecalculateIpChecksum(packet, ref address))
                    {
                        Interlocked.Increment(ref _counters[NativeTtlLoop.Rewritten]);

                        // A stream of these means the adapter is no longer sending at the
                        // value natively and every game packet is being diverted again.
                        if (!address.Impostor && _drift.NoteRewrite(DateTime.UtcNow.Ticks))
                        {
                            ReassertAfterDrift();
                        }
                    }
                    else
                    {
                        // The IPv4 header checksum covers the TTL, so a packet we changed
                        // and could not re-checksum is one the next hop drops. Putting it
                        // back the way it arrived costs the rewrite for this packet and
                        // keeps the connection working, which is the right way round.
                        packet[rewrite.Offset] = rewrite.Previous;
                        Interlocked.Increment(ref _counters[NativeTtlLoop.ChecksumFailures]);

                        NoteChecksumFailure();
                    }
                }

                if (MinecraftHandshakeSplit.TryCreateSegments(
                    packet, Settings.Guard, out var first, out var second, out var transfer))
                {
                    var firstAddress = address;
                    var secondAddress = address;
                    // Unlike a TTL-only edit, segmentation changes the TCP pseudo-header
                    // and payload. Prepare both checksums before injecting anything.
                    if (WinDivertHandle.CalculateChecksums(first, ref firstAddress)
                        && WinDivertHandle.CalculateChecksums(second, ref secondAddress)
                        && handle.Send(first, ref firstAddress)
                        && handle.Send(second, ref secondAddress))
                    {
                        NoteMinecraftSplit(transfer);

                        continue;
                    }

                    // If only the prefix was sent, the unchanged original overlaps it
                    // with identical bytes. TCP reassembly safely supplies the remainder.
                    NoteMinecraftSplitFailure();
                }

                handle.Send(packet, ref address);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Takes down a rule whose worker died on its own.</summary>
    private void TearDownAfterFailure(WinDivertHandle handle)
    {
        lock (_gate)
        {
            // A stop or a re-apply may have replaced the rule while this was queued;
            // tearing down the one that is running now would be a fresh outage.
            if (!ReferenceEquals(_handle, handle))
            {
                return;
            }

            Clear();
        }
    }

    /// <summary>Returns false when the packet should be dropped rather than forwarded.</summary>
    /// <param name="change">
    /// Where the TTL was written and what was there before, or null when nothing changed.
    /// The caller needs both to put the packet back exactly as it arrived.
    /// </param>
    /// <remarks>
    /// Internal so the drop decision can be pinned without a driver: which outbound IPv6
    /// packets survive this method is the difference between a disguised connection and
    /// one that resolves no names, and it is not something to discover on a user's laptop.
    /// </remarks>
    /// <param name="impostor">
    /// The packet was injected by another driver - a game booster (ExitLag, GearUP…) or a
    /// VPN client. WinDivert takes one off the TTL of such a packet when it is re-injected
    /// (its guard against driver loops), so writing the configured value would put it on
    /// the wire one lower: 64 after our send, 63 after the phone - exactly the tethering
    /// tell this mode exists to hide. One more is written to cancel that out.
    /// </param>
    internal bool TryFix(Span<byte> packet, out (int Offset, byte Previous)? change, bool impostor = false)
    {
        change = null;

        if (packet.Length < 20)
        {
            return true;
        }

        var version = packet[0] >> 4;
        var settings = Settings;

        if (version == 6)
        {
            if (settings.DropIPv6)
            {
                switch (HotspotIpv6Policy.Decide(packet))
                {
                    case Ipv6Disposition.Drop:
                        Interlocked.Increment(ref _counters[NativeTtlLoop.IPv6Dropped]);
                        return false;

                    // Never reaches the operator, and neighbour discovery is discarded by
                    // the receiver unless its hop limit is still 255. Rewriting it would
                    // break the plumbing the exemption exists to protect.
                    case Ipv6Disposition.ForwardOnLink:
                        Interlocked.Increment(ref _counters[NativeTtlLoop.IPv6Forwarded]);
                        return true;

                    default:
                        Interlocked.Increment(ref _counters[NativeTtlLoop.IPv6Forwarded]);
                        break;
                }
            }

            if (packet.Length < 40)
            {
                return true;
            }

            // This one does leave the phone, so it is rewritten like any other packet: an
            // exempt query still carrying the routed-once value would be a tell of exactly
            // the kind the rest of this class exists to remove.
            change = Rewrite(packet, offset: 7, settings, impostor);
            return true;
        }

        if (version != 4)
        {
            return true;
        }

        change = Rewrite(packet, offset: 8, settings, impostor);
        return true;
    }

    internal static bool RecalculateIpChecksum(Span<byte> packet, ref WinDivertAddress address)
    {
        if (packet.Length < 20)
        {
            return false;
        }

        if ((packet[0] >> 4) == 6)
        {
            // Hop limit is outside the transport checksum; IPv6 has no header checksum.
            return packet.Length >= 40;
        }

        var headerLength = (packet[0] & 0x0F) * 4;
        if ((packet[0] >> 4) != 4 || headerLength < 20 || headerLength > packet.Length)
        {
            return false;
        }

        // Do not repair the DPI engine's deliberately invalid TCP decoys or alter
        // checksum-offload flags. Only the IPv4 header changed with the TTL.
        packet[10] = packet[11] = 0;
        uint sum = 0;
        for (var i = 0; i < headerLength; i += 2)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(packet[i..]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        BinaryPrimitives.WriteUInt16BigEndian(packet[10..], (ushort)~sum);
        address.IPChecksum = true;
        return true;
    }

    /// <summary>
    /// The guard, as a pure function, so the invariant can be tested without a driver.
    /// </summary>
    /// <returns>Where the TTL was written and what was there, or null if untouched.</returns>
    internal static (int Offset, byte Previous)? Rewrite(
        Span<byte> packet,
        int offset,
        TtlFixSettings settings,
        bool impostor = false)
    {
        var target = TargetTimeToLive(settings, impostor);
        var current = packet[offset];

        // Second half of the guard: a strategy's low-TTL decoy must reach the wire
        // exactly as the engine built it.
        if (current < settings.Guard)
        {
            return null;
        }

        // Already ours. Re-injected packets can come back around, and rewriting a
        // value to itself forever would be a loop rather than a fix.
        if (current == target)
        {
            return null;
        }

        packet[offset] = target;
        return (offset, current);
    }

    /// <summary>
    /// The value to write so the packet leaves the machine at the configured TTL.
    /// </summary>
    /// <remarks>
    /// Re-injecting an impostor costs it one hop inside WinDivert, so it is written one
    /// higher. Without this every packet a game booster's driver hands on - which while
    /// it runs is the game's whole connection - reached the operator at 63.
    /// </remarks>
    internal static byte TargetTimeToLive(TtlFixSettings settings, bool impostor)
        => impostor ? (byte)Math.Min(255, settings.TimeToLive + 1) : settings.TimeToLive;

    public void Dispose()
    {
        Clear();
        _native.Dispose();
    }
}
