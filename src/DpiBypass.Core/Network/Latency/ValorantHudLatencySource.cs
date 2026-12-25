using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text.RegularExpressions;
using DpiBypass.Core.Logging;
using Tesseract;

namespace DpiBypass.Core.Network;

public sealed record ScreenCaptureRegion(int X, int Y, int Width, int Height)
{
    // The selector is meant to contain one numeric HUD value. Keeping the upper bound
    // tight also prevents an accidentally selected desktop from being enlarged for OCR.
    public bool IsValid => Width is >= 12 and <= 800 && Height is >= 8 and <= 300;

    public override string ToString() => $"{X},{Y} · {Width}×{Height}";
}

/// <summary>Reads VALORANT's Network RTT number from a user-selected screen rectangle.</summary>
public sealed partial class ValorantHudLatencySource : IGameLatencySource, IDisposable
{
    private const string ValorantProcess = "VALORANT-Win64-Shipping";
    private static readonly TimeSpan SamplePeriod = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How sure the reader has to be. A frame it cannot read is only left out; a wrong
    /// number would be shown as the ping.
    /// </summary>
    private const float MinimumConfidence = 0.80f;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private TesseractEngine? _engine;
    private bool _disposed;

    public ScreenCaptureRegion? Region { get; set; }

    public bool CanMeasure(LatencyEndpoint endpoint)
        => Region is { IsValid: true }
        && endpoint.ApplicationProtocol == LatencyProtocol.Udp
        && endpoint.Label.Contains("VALORANT", StringComparison.OrdinalIgnoreCase);

    public async Task<GameLatencySeries> MeasureAsync(
        LatencyEndpoint endpoint,
        LatencyProbeRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Region is not { IsValid: true } region)
        {
            return new GameLatencySeries { Instrument = "VALORANT Network RTT (ekran)", Failure = "Ekran alanı seçilmedi." };
        }

        var gameWindow = FindGameWindow();
        if (gameWindow is null)
        {
            return new GameLatencySeries
            {
                Instrument = "VALORANT Network RTT (ekran)",
                Failure = "VALORANT penceresi bulunamadı.",
            };
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!BringToForeground(gameWindow))
            {
                return new GameLatencySeries
                {
                    Instrument = "VALORANT Network RTT (ekran)",
                    Failure = "Network RTT ölçümü için VALORANT ön plana alınamadı.",
                };
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            if (!IsForeground(gameWindow.ProcessId))
            {
                return new GameLatencySeries
                {
                    Instrument = "VALORANT Network RTT (ekran)",
                    Failure = "Network RTT ölçümü sırasında VALORANT ön planda değil.",
                };
            }

            var engine = GetEngine();
            var samples = new List<double>();
            var frames = Math.Max(1, request.ProbeCount + request.WarmupCount);

            for (var index = 0; index < frames; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var value = IsForeground(gameWindow.ProcessId)
                    ? ReadFrame(engine, region)
                    : null;
                if (index >= request.WarmupCount && value is { } measured)
                {
                    samples.Add(measured);
                }

                if (index + 1 < frames)
                {
                    await Task.Delay(SamplePeriod, cancellationToken).ConfigureAwait(false);
                }
            }

            return new GameLatencySeries
            {
                Instrument = "VALORANT Network RTT (ekran)",
                FramesRead = request.ProbeCount,
                Samples = samples,
                Failure = samples.Count < Math.Ceiling(request.ProbeCount * 0.80)
                    ? "Network RTT değeri karelerin en az %80'inde okunamadı."
                    : null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warning($"latency.hud: ekran okunamadı ({ex.Message}).");
            return new GameLatencySeries
            {
                Instrument = "VALORANT Network RTT (ekran)",
                FramesRead = request.ProbeCount,
                Failure = "Ekrandaki sayı okunamadı.",
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Makes the game's pixels visible before the region-selection overlay opens.</summary>
    public static bool TryBringGameToForeground()
    {
        var window = FindGameWindow();
        return window is not null && BringToForeground(window);
    }

    private static GameWindow? FindGameWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        Process[] processes = [];
        try
        {
            processes = Process.GetProcessesByName(ValorantProcess);
            foreach (var process in processes)
            {
                var handle = process.MainWindowHandle;
                if (handle != 0)
                {
                    return new GameWindow(handle, process.Id);
                }
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static bool BringToForeground(GameWindow window)
    {
        if (IsForeground(window.ProcessId))
        {
            return true;
        }

        _ = ShowWindow(window.Handle, 9); // SW_RESTORE
        return SetForegroundWindow(window.Handle) || IsForeground(window.ProcessId);
    }

    private static bool IsForeground(int processId)
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(foreground, out var foregroundProcessId);
        return foregroundProcessId == (uint)processId;
    }

    /// <summary>
    /// Frees the OCR engine while nothing is being measured.
    /// </summary>
    /// <remarks>
    /// Tesseract's English LSTM model is a four megabyte data file that becomes tens of
    /// megabytes of native allocations once loaded, and it used to stay loaded for the
    /// life of the process after a single measurement - memory held, for the whole time
    /// the app sits in the notification area, for a screen region nobody is reading. It
    /// is rebuilt lazily on the next frame, so the cost is the first few hundred
    /// milliseconds of the next run and the saving is every minute between runs. A
    /// measurement in flight owns the gate and its engine is not this call's to dispose,
    /// so a busy source is simply left alone; the run's own end releases it.
    /// </remarks>
    public void ReleaseIdleResources()
    {
        if (_disposed || !_gate.Wait(0))
        {
            return;
        }

        try
        {
            var engine = _engine;
            _engine = null;
            engine?.Dispose();
        }
        catch (Exception)
        {
            // Giving memory back is best effort; a failure here must not end a run.
        }
        finally
        {
            _gate.Release();
        }
    }

    private TesseractEngine GetEngine()
    {
        if (_engine is not null)
        {
            return _engine;
        }

        var dataPath = Path.Combine(AppContext.BaseDirectory, "tessdata");
        _engine = new TesseractEngine(dataPath, "eng", EngineMode.LstmOnly);
        _engine.SetVariable("tessedit_char_whitelist", "0123456789");
        _engine.SetVariable("user_defined_dpi", "300");
        return _engine;
    }

    private static double? ReadFrame(TesseractEngine engine, ScreenCaptureRegion region)
    {
        using var captured = new Bitmap(region.Width, region.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(captured))
        {
            graphics.CopyFromScreen(region.X, region.Y, 0, 0, captured.Size, CopyPixelOperation.SourceCopy);
        }

        return ReadPicture(engine, captured);
    }

    /// <summary>The number in one picture of the game's display.</summary>
    internal double? ReadPicture(Bitmap captured) => ReadPicture(GetEngine(), captured);

    /// <remarks>
    /// <para>
    /// The number is read as a line, not as a word: as a word the engine loses thin
    /// digits, so 138 came back as 38 and a single digit as nothing.
    /// </para>
    /// <para>
    /// The panel is see-through, so the game moves behind the number. Everything darker
    /// than the brighter part of the picture is taken out first, and the picture as it
    /// was is only tried when that leaves nothing to read.
    /// </para>
    /// </remarks>
    private static double? ReadPicture(TesseractEngine engine, Bitmap captured)
    {
        using var bright = KeepBright(captured);
        return Recognize(engine, bright, scale: 2)
            ?? Recognize(engine, bright, scale: 3)
            ?? Recognize(engine, captured, scale: 2);
    }

    private static double? Recognize(TesseractEngine engine, Bitmap picture, int scale)
    {
        using var enlarged = Enlarge(picture, scale);
        using var stream = new MemoryStream();
        enlarged.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        using var pix = Pix.LoadFromMemory(stream.ToArray());
        using var page = engine.Process(pix, PageSegMode.SingleLine);

        var text = page.GetText();
        return page.GetMeanConfidence() >= MinimumConfidence ? ParseRtt(text) : null;
    }

    /// <summary>The picture made larger, in a frame of its own background.</summary>
    private static Bitmap Enlarge(Bitmap picture, int scale)
    {
        const int padding = 20;
        var enlarged = new Bitmap(
            (picture.Width * scale) + (padding * 2),
            (picture.Height * scale) + (padding * 2),
            PixelFormat.Format24bppRgb);

        using var graphics = Graphics.FromImage(enlarged);
        using var attributes = new ImageAttributes();

        // Without this the edge pixels are blended with nothing, which draws a line
        // around the picture that can be read as a digit.
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        graphics.Clear(picture.GetPixel(0, 0));
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.DrawImage(
            picture,
            new Rectangle(padding, padding, picture.Width * scale, picture.Height * scale),
            0,
            0,
            picture.Width,
            picture.Height,
            GraphicsUnit.Pixel,
            attributes);
        return enlarged;
    }

    /// <summary>The brightest part of a picture on black, in shades of grey.</summary>
    private static Bitmap KeepBright(Bitmap picture)
    {
        const int bytesPerPixel = 3;
        var area = new Rectangle(0, 0, picture.Width, picture.Height);
        var result = picture.Clone(area, PixelFormat.Format24bppRgb);
        var bits = result.LockBits(area, ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
        try
        {
            var pixels = new byte[bits.Stride * bits.Height];
            System.Runtime.InteropServices.Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length);
            KeepBright(pixels, bits.Stride, bits.Width * bytesPerPixel);
            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bits.Scan0, pixels.Length);
        }
        finally
        {
            result.UnlockBits(bits);
        }

        return result;
    }

    /// <param name="pixels">Blue, green and red bytes, row by row.</param>
    /// <param name="stride">Bytes from the start of one row to the start of the next.</param>
    /// <param name="rowBytes">Bytes of a row that belong to the picture.</param>
    internal static void KeepBright(byte[] pixels, int stride, int rowBytes)
    {
        var darkest = 255;
        var brightest = 0;
        for (var row = 0; row + rowBytes <= pixels.Length; row += stride)
        {
            for (var at = row; at < row + rowBytes; at += 3)
            {
                var grey = Grey(pixels, at);
                darkest = Math.Min(darkest, grey);
                brightest = Math.Max(brightest, grey);
            }
        }

        // An even picture has no text to bring out; stretching it would only turn its
        // noise into shapes.
        var stretch = brightest - darkest >= 40;
        var floor = darkest + ((brightest - darkest) * 0.6);

        for (var row = 0; row + rowBytes <= pixels.Length; row += stride)
        {
            for (var at = row; at < row + rowBytes; at += 3)
            {
                var grey = Grey(pixels, at);
                var value = (byte)(!stretch
                    ? grey
                    : grey <= floor ? 0 : Math.Min(255, (grey - floor) * 255 / (brightest - floor)));
                pixels[at] = value;
                pixels[at + 1] = value;
                pixels[at + 2] = value;
            }
        }

        static int Grey(byte[] pixels, int at)
            => ((pixels[at] * 114) + (pixels[at + 1] * 587) + (pixels[at + 2] * 299)) / 1000;
    }

    internal static double? ParseRtt(string? text)
    {
        var match = Digits().Match(text ?? string.Empty);
        return match.Success
            && double.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value is >= 0 and <= 2000
                ? value
                : null;
    }

    [GeneratedRegex(@"\d{1,4}", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    private sealed record GameWindow(nint Handle, int ProcessId);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine?.Dispose();
        _gate.Dispose();
    }
}
