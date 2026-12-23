using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DpiBypass.Core.Vodafone;

/// <summary>What the native loop reports while it runs. Values match <c>ttl.rs</c>.</summary>
internal enum NativeTtlEvent : uint
{
    Drift = 1,
    LoginSplit = 2,
    TransferSplit = 3,
    SplitFailed = 4,
    ChecksumFailed = 5,
}

/// <summary>
/// The hotspot packet loop, in Rust, behind the same rules as the managed one.
/// </summary>
/// <remarks>
/// <para>
/// This is the one place where every single packet of a connection can end up in this
/// process: a game booster's packets are never at the right TTL when they arrive, so all
/// of them are diverted. The native loop takes them from the driver up to 64 at a time and
/// edits them where they lie, without a transition to managed code per packet and without
/// ever being paused by a garbage collection.
/// </para>
/// <para>
/// It is an accelerator, not a dependency. If the library is missing, blocked or from
/// another build, <see cref="HotspotTtlFix"/> runs its own loop and the feature behaves
/// the same; the tests feed both the same packets.
/// </para>
/// </remarks>
internal sealed unsafe class NativeTtlLoop
{
    internal const string FileName = "DpiBypass.Native.dll";

    private const uint Abi = 2;

    /// <summary>Slots of the counter block, which mirrors <c>Counters</c> in ttl.rs.</summary>
    internal const int Rewritten = 0, IPv6Dropped = 1, IPv6Forwarded = 2, ChecksumFailures = 3, Batches = 4, Stop = 5;

    internal const int CounterSlots = 6;

    private readonly delegate* unmanaged<Driver*, nint, Rule*, long*, delegate* unmanaged<nint, uint, void>, nint, int> _run;
    private readonly nint _queue;
    private readonly Driver _driver;

    /// <summary>The WinDivert entry points the loop calls. Handed over so a test can stand in for them.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Driver
    {
        public nint Receive;
        public nint Send;
        public nint Checksums;
        public nint LastError;
        public nint Shutdown;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rule
    {
        public byte TimeToLive;
        public byte Guard;
        public byte DropIPv6;
        public byte Reserved;
    }

    private NativeTtlLoop(nint library, Driver driver)
    {
        _run = (delegate* unmanaged<Driver*, nint, Rule*, long*, delegate* unmanaged<nint, uint, void>, nint, int>)
            NativeLibrary.GetExport(library, "dpb_ttl_run");
        _queue = NativeLibrary.GetExport(library, "dpb_queue_run");
        _driver = driver;
    }

    /// <summary>The same library's smart queue, for <c>DriverLineShaper</c>.</summary>
    internal (nint Entry, Driver Driver) SmartQueue => (_queue, _driver);

    private static readonly Lazy<(NativeTtlLoop? Loop, string? Problem)> Installed = new(LoadInstalled);

    /// <summary>The loop shipped with the app, or null and the reason it cannot be used.</summary>
    internal static NativeTtlLoop? TryGet(out string? problem)
    {
        (var loop, problem) = Installed.Value;
        return loop;
    }

    private static (NativeTtlLoop? Loop, string? Problem) LoadInstalled()
    {
        try
        {
            // Full paths: this process is elevated, and the search order is not something
            // to leave to whatever folder it was started from.
            var driver = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "WinDivert.dll"));
            var kernel = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "kernel32.dll"));
            return (Load(Path.Combine(AppContext.BaseDirectory, FileName), new Driver
            {
                Receive = NativeLibrary.GetExport(driver, "WinDivertRecvEx"),
                Send = NativeLibrary.GetExport(driver, "WinDivertSendEx"),
                Checksums = NativeLibrary.GetExport(driver, "WinDivertHelperCalcChecksums"),
                LastError = NativeLibrary.GetExport(kernel, "GetLastError"),
                Shutdown = NativeLibrary.GetExport(driver, "WinDivertShutdown"),
            }), null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return (null, ex.Message);
        }
    }

    internal static NativeTtlLoop Load(string path, Driver driver)
    {
        var library = NativeLibrary.Load(path);
        var version = ((delegate* unmanaged<uint>)NativeLibrary.GetExport(library, "dpb_abi_version"))();
        return version == Abi
            ? new NativeTtlLoop(library, driver)
            : throw new EntryPointNotFoundException($"{FileName} is from another build (ABI {version}, expected {Abi}).");
    }

    /// <summary>
    /// Runs on the calling thread until the handle is shut down.
    /// </summary>
    /// <param name="counters">A pinned array of <see cref="CounterSlots"/>, updated as it runs.</param>
    /// <returns>Zero after a shutdown, a Win32 error, or a negative number for a fault of its own.</returns>
    internal int Run(nint handle, TtlFixSettings settings, long[] counters, Action<NativeTtlEvent> onEvent)
    {
        var context = GCHandle.Alloc(onEvent);
        try
        {
            var driver = _driver;
            var rule = new Rule
            {
                TimeToLive = settings.TimeToLive,
                Guard = (byte)settings.Guard,
                DropIPv6 = settings.DropIPv6 ? (byte)1 : (byte)0,
            };
            fixed (long* block = counters)
            {
                return _run(&driver, handle, &rule, block, &OnEvent, GCHandle.ToIntPtr(context));
            }
        }
        finally
        {
            context.Free();
        }
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(nint context, uint kind)
    {
        try
        {
            ((Action<NativeTtlEvent>)GCHandle.FromIntPtr(context).Target!)((NativeTtlEvent)kind);
        }
        catch (Exception)
        {
            // An exception must not cross into the native caller, and a log line that
            // could not be written is no reason to stop forwarding packets.
        }
    }
}
