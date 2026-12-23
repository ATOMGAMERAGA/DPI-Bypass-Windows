using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace DpiBypass.Core.Updates;

/// <summary>Asks what the newest version is, and fetches its setup.</summary>
/// <remarks>
/// Sends nothing about the user or the machine: two plain downloads from the project's
/// release page.
/// </remarks>
public sealed class UpdateClient : IDisposable
{
    private const string FolderPrefix = "DpiBypass-Update-";
    private const int LargestManifest = 64 * 1024;
    private const int Attempts = 6;

    private readonly HttpClient _http;
    private readonly TimeSpan _silence;
    private readonly TimeSpan _pause;

    /// <param name="handler">For tests.</param>
    /// <param name="silence">How long a download may deliver nothing before it is tried again.</param>
    /// <param name="pause">Between two tries, times the number of tries so far.</param>
    public UpdateClient(HttpMessageHandler? handler = null, TimeSpan? silence = null, TimeSpan? pause = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) })
        {
            // The setup is as slow as the line is. Silence is what ends a try, not length.
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = LargestManifest,
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DpiBypass", null));
        _silence = silence ?? TimeSpan.FromSeconds(30);
        _pause = pause ?? TimeSpan.FromSeconds(2);
    }

    /// <summary>The newest version. Throws when it cannot be found out.</summary>
    public async Task<AppUpdate> LatestAsync(CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_silence);
        try
        {
            var json = await _http.GetStringAsync(AppUpdate.Manifest, deadline.Token).ConfigureAwait(false);
            return AppUpdate.Parse(json) ?? throw new InvalidDataException("UPDATE_MANIFEST_INVALID");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("UPDATE_CHECK_TIMEOUT");
        }
    }

    /// <summary>
    /// Fetches the setup into a new folder of its own and returns its path, once it is
    /// exactly the file the release describes.
    /// </summary>
    /// <remarks>
    /// A line that drops is picked up where it left off: on a phone's connection a file
    /// of this size rarely arrives in one piece.
    /// </remarks>
    public async Task<string> DownloadAsync(AppUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), FolderPrefix + Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(folder, update.SetupName);
        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        await ReceiveAsync(update, file, progress, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex) when (attempt < Attempts && !cancellationToken.IsCancellationRequested
                        && ex is HttpRequestException or IOException or OperationCanceledException && !IsFull(ex))
                    {
                        await Task.Delay(_pause * attempt, cancellationToken).ConfigureAwait(false);
                    }
                }

                file.Position = 0;
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
                if (hash != update.Sha256) throw new InvalidDataException("UPDATE_DAMAGED");
            }

            return path;
        }
        catch
        {
            Remove(folder);
            throw;
        }
    }

    private async Task ReceiveAsync(AppUpdate update, FileStream file, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        quiet.CancelAfter(_silence);

        using var request = new HttpRequestMessage(HttpMethod.Get, update.Setup);
        if (file.Length > 0) request.Headers.Range = new RangeHeaderValue(file.Length, null);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        // A server that ignores the range starts from the beginning, and so does the file.
        if (response.StatusCode != HttpStatusCode.PartialContent
            || response.Content.Headers.ContentRange?.From is { } from && from != file.Length)
        {
            file.SetLength(0);
        }

        file.Position = file.Length;
        await using var body = await response.Content.ReadAsStreamAsync(quiet.Token).ConfigureAwait(false);
        var buffer = new byte[1 << 16];
        while (file.Length < update.Size)
        {
            quiet.CancelAfter(_silence);
            var read = await body.ReadAsync(buffer, quiet.Token).ConfigureAwait(false);
            if (read == 0) throw new IOException("UPDATE_CUT_SHORT");
            if (file.Length + read > update.Size) throw new InvalidDataException("UPDATE_DAMAGED");
            await file.WriteAsync(buffer.AsMemory(0, read), quiet.Token).ConfigureAwait(false);
            progress?.Report((double)file.Length / update.Size);
        }
    }

    /// <summary>Why it did not work, in words for the user.</summary>
    public static string Describe(Exception exception) => exception switch
    {
        InvalidDataException => "İnen dosya bozuk çıktı, bu yüzden kurulmadı. Yeniden denersen baştan indirilir.",
        _ when IsFull(exception) => "Diskte yeterli yer yok. Biraz yer açıp yeniden dene.",
        UnauthorizedAccessException => "Windows geçici klasöre yazmaya izin vermedi. Bilgisayarı yeniden başlatıp tekrar dene.",
        _ => "İndirme tamamlanamadı. İnternet bağlantını kontrol edip yeniden dene.",
    };

    /// <summary>A disk with no room left will not have any on the next try either.</summary>
    private static bool IsFull(Exception exception) => exception is IOException && (exception.HResult & 0xFFFF) is 0x27 or 0x70;

    /// <summary>Clears away what earlier updates left behind; what is still in use stays.</summary>
    public static void RemoveLeftovers()
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(Path.GetTempPath(), FolderPrefix + "*")) Remove(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only space; the next launch tries again.
        }
    }

    public static void Remove(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => _http.Dispose();
}
