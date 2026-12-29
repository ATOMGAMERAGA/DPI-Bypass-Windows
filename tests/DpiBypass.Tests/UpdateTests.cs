using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using DpiBypass.Core.Config;
using DpiBypass.Core.Updates;
using Xunit;

namespace DpiBypass.Tests;

public sealed class UpdateTests
{
    private static readonly byte[] Setup = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31 >> 3))];
    private static readonly AppUpdate Update = new(new Version(1, 1, 0, 210), Setup.Length, Convert.ToHexStringLower(SHA256.HashData(Setup)), []);

    private static string Manifest(object? version = null, object? size = null, object? sha256 = null, object? notes = null)
        => JsonSerializer.Serialize(new
        {
            version = version ?? "1.1.0.210",
            size = size ?? 87_000_000,
            sha256 = sha256 ?? new string('A', 64),
            notes = notes ?? new[] { "Bir yenilik." },
        });

    [Fact]
    public void ACompleteDescriptionIsRead()
    {
        var update = AppUpdate.Parse(Manifest())!;

        Assert.Equal(new Version(1, 1, 0, 210), update.Version);
        Assert.Equal(87_000_000, update.Size);
        Assert.Equal(new string('a', 64), update.Sha256);
        Assert.Equal(["Bir yenilik."], update.Notes);
        Assert.Equal(
            "https://github.com/ATOMGAMERAGA/DPI-Bypass-Windows/releases/download/v1.1.0.210/DpiBypass-Setup-1.1.0.210.exe",
            update.Setup.AbsoluteUri);
    }

    [Fact]
    public void AnythingLessIsNoUpdate()
    {
        foreach (var bad in new[]
        {
            "", "Not Found", "[]", "null", "{}",
            Manifest(version: "1.1.0"), Manifest(version: "1.1.0.210/../../x"), Manifest(version: 5),
            Manifest(size: 0), Manifest(size: -5), Manifest(size: 5_000_000_000), Manifest(size: "87"),
            Manifest(sha256: "abc"), Manifest(sha256: new string('z', 64)),
        })
        {
            Assert.True(AppUpdate.Parse(bad) is null, bad);
        }
    }

    [Fact]
    public void NotesAreKeptShortAndPlain()
    {
        var update = AppUpdate.Parse(Manifest(notes: new object[] { "  bir\r\niki ", "", 7, new string('x', 500) }.Concat(Enumerable.Repeat<object>("y", 20))))!;

        Assert.Equal("bir iki", update.Notes[0]);
        Assert.Equal(221, update.Notes[1].Length);
        Assert.Equal(8, update.Notes.Count);
        Assert.Empty(AppUpdate.Parse(Manifest(notes: "metin"))!.Notes);
    }

    [Theory]
    [InlineData("1.1.0.209", true)]
    [InlineData("1.0.9.900", true)]
    [InlineData("1.1.0.210", false)]
    [InlineData("1.1.0.211", false)]
    [InlineData("1.2.0.1", false)]
    [InlineData("1.0.0.0", false)] // Built by hand: it has no number to compare.
    [InlineData("1.0.0", false)]
    public void OnlyANewerReleaseIsOffered(string running, bool offered)
        => Assert.Equal(offered, Update.IsNewerThan(Version.Parse(running)));

    [Fact]
    public void AChangeNobodyAskedForIsNotASetting()
    {
        var settings = new AppSettings();
        Assert.True(settings.CheckForUpdates);
        Assert.Null(settings.DismissedUpdate);
    }

    /// <summary>A release has to reach a running app the same hour, and a failed look soon after.</summary>
    [Fact]
    public void AReleaseIsNoticedSoon()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), UpdateSchedule.After(0));
        Assert.Equal(TimeSpan.FromMinutes(1), UpdateSchedule.After(1));

        var waits = Enumerable.Range(1, 20).Select(UpdateSchedule.After).ToArray();
        Assert.Equal(waits.Order(), waits);
        Assert.Equal(TimeSpan.FromMinutes(10), waits[^1]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, false)]
    [InlineData(299, false)]
    [InlineData(300, true)]
    [InlineData(86_400, true)]
    public void OpeningTheWindowLooksAgainUnlessItJustDid(int? seconds, bool due)
        => Assert.Equal(due, UpdateSchedule.IsDue(seconds is { } age ? TimeSpan.FromSeconds(age) : null));

    [Fact]
    public async Task TheNewestVersionIsAskedForWithoutSayingWhoIsAsking()
    {
        var server = new Server(_ => new HttpResponseMessage { Content = new StringContent(Manifest()) });
        using var client = new UpdateClient(server);

        Assert.Equal(new Version(1, 1, 0, 210), (await client.LatestAsync()).Version);

        var request = Assert.Single(server.Requests);
        Assert.Equal("https://github.com/ATOMGAMERAGA/DPI-Bypass-Windows/releases/latest/download/update.json", request.Url);
        Assert.Equal("DpiBypass", request.Agent);
    }

    [Fact]
    public async Task ACheckThatGetsNoAnswerSaysSo()
    {
        using var missing = new UpdateClient(new Server(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        await Assert.ThrowsAsync<HttpRequestException>(() => missing.LatestAsync());

        using var portal = new UpdateClient(new Server(_ => new HttpResponseMessage { Content = new StringContent("<html>Giriş yap</html>") }));
        await Assert.ThrowsAsync<InvalidDataException>(() => portal.LatestAsync());

        using var endless = new UpdateClient(new Server(_ => new HttpResponseMessage { Content = new ByteArrayContent(new byte[100_000]) }));
        await Assert.ThrowsAsync<HttpRequestException>(() => endless.LatestAsync());

        using var silent = new UpdateClient(new Server(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        }), silence: TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAsync<TimeoutException>(() => silent.LatestAsync());
    }

    [Fact]
    public async Task TheSetupArrivesWholeAndProgressOnlyGrows()
    {
        using var client = Client(_ => Whole(Setup));
        var progress = new Steps();

        var path = await client.DownloadAsync(Update, progress);

        Assert.Equal("DpiBypass-Setup-1.1.0.210.exe", Path.GetFileName(path));
        Assert.Equal(Setup, await File.ReadAllBytesAsync(path));
        Assert.Equal(progress.Seen.Order(), progress.Seen);
        Assert.Equal(1, progress.Seen[^1]);
        UpdateClient.Remove(Path.GetDirectoryName(path)!);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task ALineThatDropsIsPickedUpWhereItLeftOff()
    {
        var server = new Server(request =>
        {
            var from = (int)(request.Range ?? 0);
            var response = Whole(Setup[from..Math.Min(from + 120_000, Setup.Length)]);
            if (from == 0) return response;
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, Setup.Length - 1, Setup.Length);
            return response;
        });
        using var client = new UpdateClient(server, pause: TimeSpan.Zero);

        var path = await client.DownloadAsync(Update);

        Assert.Equal(Setup, await File.ReadAllBytesAsync(path));
        Assert.Equal([null, 120_000, 240_000], server.Requests.Select(request => request.Range));
        UpdateClient.Remove(Path.GetDirectoryName(path)!);
    }

    [Fact]
    public async Task AServerThatStartsOverIsFollowed()
    {
        var calls = 0;
        using var client = Client(_ => Whole(calls++ == 0 ? Setup[..100_000] : Setup));

        var path = await client.DownloadAsync(Update);

        Assert.Equal(Setup, await File.ReadAllBytesAsync(path));
        UpdateClient.Remove(Path.GetDirectoryName(path)!);
    }

    [Fact]
    public async Task ASetupThatIsNotTheOneDescribedIsNeverHandedOver()
    {
        var other = Setup.ToArray();
        other[^1] ^= 1;
        foreach (var body in new[] { other, [.. Setup, 0] })
        {
            var folders = Folders();
            using var client = Client(_ => Whole(body));
            await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(Update));
            Assert.Empty(Folders().Except(folders));
        }
    }

    [Fact]
    public async Task ADownloadThatNeverSucceedsGivesUp()
    {
        var server = new Server(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        using var client = new UpdateClient(server, pause: TimeSpan.Zero);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.DownloadAsync(Update));

        Assert.Equal(6, server.Requests.Count);
    }

    [Fact]
    public async Task StoppingADownloadLeavesNothingBehind()
    {
        var folders = Folders();
        using var stop = new CancellationTokenSource();
        using var client = Client(_ => Whole(Setup));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.DownloadAsync(Update, new Steps { Then = stop.Cancel }, stop.Token));

        Assert.Empty(Folders().Except(folders));
    }

    [Fact]
    public void EveryFailureHasWordsForTheUser()
    {
        var said = new Exception[]
        {
            new InvalidDataException("UPDATE_DAMAGED"), new HttpRequestException("x"), new UnauthorizedAccessException(),
            new IOException("x", unchecked((int)0x80070070)),
        }.Select(UpdateClient.Describe).ToArray();

        Assert.Equal(said.Length, said.Distinct().Count());
        Assert.All(said, text => Assert.DoesNotContain('_', text));
        Assert.Contains("Diskte", said[3]);
    }

    /// <summary>Two programs and Setup agree on these only by spelling them the same.</summary>
    [Fact]
    public void TheAppTheWindowAndSetupSpeakTheSameLanguage()
    {
        var window = Read("native", "updater", "src", "windows.rs");
        var main = Read("native", "updater", "src", "main.rs");
        var setup = Read("installer", "DpiBypass.iss");
        var app = Read("src", "DpiBypass.App", "UpdateInstaller.cs");

        Assert.Contains("const CLASS: &str = \"DpiBypassUpdater\"", window);
        Assert.Contains("FindWindowByClassName('DpiBypassUpdater')", setup);
        Assert.Contains("const PROGRESS: u32 = 0x8001", window);
        Assert.Contains("PostMessage(Window, $8001,", setup);
        Assert.Contains("/UPDATE=1", window);
        Assert.Contains("{param:UPDATE|0}", setup);
        Assert.Contains("b\"started\\n\"", window);
        Assert.Contains("== \"started\"", app);
        Assert.Contains("REFUSED: i32 = 3", main);
        Assert.Contains("DAMAGED: i32 = 4", main);
        Assert.Contains("3 => UpdateStart.Refused", app);
        Assert.Contains("4 => UpdateStart.Damaged", app);
        foreach (var name in new[] { "--setup", "--sha256", "--app", "--version", "--resume", "--light", "--still" })
        {
            Assert.Contains($"\"{name}\"", main);
            Assert.Contains($"\"{name}\"", app);
        }

        Assert.Contains("command.arg(\"--resume\")", window);
    }

    private static string Read(params string[] path) => File.ReadAllText(RepoFiles.Find(path));

    private static UpdateClient Client(Func<Request, HttpResponseMessage> answer) => new(new Server(answer), pause: TimeSpan.Zero);

    private static HttpResponseMessage Whole(byte[] body) => new() { Content = new ByteArrayContent(body) };

    private static string[] Folders() => Directory.GetDirectories(Path.GetTempPath(), "DpiBypass-Update-*");

    private sealed record Request(string Url, string Agent, long? Range);

    private sealed class Steps : IProgress<double>
    {
        public List<double> Seen { get; } = [];

        public Action? Then { get; init; }

        public void Report(double value)
        {
            Seen.Add(value);
            Then?.Invoke();
        }
    }

    private sealed class Server : HttpMessageHandler
    {
        private readonly Func<Request, CancellationToken, Task<HttpResponseMessage>> _answer;

        public Server(Func<Request, HttpResponseMessage> answer) => _answer = (request, _) => Task.FromResult(answer(request));

        public Server(Func<CancellationToken, Task<HttpResponseMessage>> answer) => _answer = (_, token) => answer(token);

        public List<Request> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        {
            var request = new Request(
                message.RequestUri!.AbsoluteUri, message.Headers.UserAgent.ToString(), message.Headers.Range?.Ranges.Single().From);
            Requests.Add(request);
            return _answer(request, cancellationToken);
        }
    }
}
