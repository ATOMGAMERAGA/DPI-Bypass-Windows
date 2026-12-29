using System.Diagnostics;
using DpiBypass.Core.Ipc;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>The command line's way into the running app: DpiBypass.exe search, enable, status…</summary>
public sealed class ControlServerTests
{
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(20);

    private readonly string _pipe = $"DpiBypass.Tests.{Guid.NewGuid():N}";

    private Task<ControlResponse?> Ask(string command, TimeSpan? timeout = null)
        => ControlClient.SendAsync(new ControlRequest { Command = command }, _pipe, timeout ?? Plenty, CancellationToken.None);

    /// <summary>
    /// A search takes a minute. It used to be cut off after five seconds, and the command
    /// line then said that the app was not running.
    /// </summary>
    [Fact]
    public async Task ACommandMayTakeLongerThanSendingItMay()
    {
        await using var server = new ControlServer(
            async request =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                return ControlResponse.Success(request.Command);
            },
            null, _pipe, requestTimeout: TimeSpan.FromSeconds(1));
        server.Start();

        var answer = await Ask("search");

        Assert.NotNull(answer);
        Assert.True(answer.Ok);
        Assert.Equal("search", answer.Text);
    }

    [Fact]
    public async Task AShortQuestionDoesNotWaitBehindALongCommand()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ControlServer(
            async request =>
            {
                if (request.Command == "search")
                {
                    started.SetResult();
                    await release.Task;
                }

                return ControlResponse.Success(request.Command);
            },
            null, _pipe, ControlProtocol.RequestTimeout);
        server.Start();

        var search = Ask("search");
        await started.Task.WaitAsync(Plenty);

        Assert.Equal("status", (await Ask("status"))?.Text);
        Assert.False(search.IsCompleted);

        release.SetResult();
        Assert.Equal("search", (await search)?.Text);
    }

    [Fact]
    public async Task AFailingCommandIsAnsweredAndTheNextOneStillWorks()
    {
        await using var server = new ControlServer(
            request => request.Command == "bad"
                ? throw new InvalidOperationException("Ağ bağlantısı kesik.")
                : Task.FromResult(ControlResponse.Success("tamam")),
            null, _pipe, ControlProtocol.RequestTimeout);
        server.Start();

        var failed = await Ask("bad");
        Assert.NotNull(failed);
        Assert.False(failed.Ok);
        Assert.Equal("Ağ bağlantısı kesik.", failed.Text);

        // More than are served at once, so every place is given back.
        for (var i = 0; i < ControlProtocol.MaxClients * 2; i++)
        {
            Assert.True((await Ask("status"))?.Ok);
        }
    }

    [Fact]
    public async Task StoppingDoesNotWaitForACommandThatIsStillRunning()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<ControlResponse>();
        var server = new ControlServer(
            _ =>
            {
                started.SetResult();
                return never.Task;
            },
            null, _pipe, ControlProtocol.RequestTimeout);
        server.Start();

        var pending = Ask("search");
        await started.Task.WaitAsync(Plenty);

        var clock = Stopwatch.StartNew();
        await server.DisposeAsync();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Took {clock.Elapsed}.");
        Assert.Null(await pending.WaitAsync(Plenty));
    }

    [Theory]
    [InlineData(ControlProtocol.Commands.Enable)]
    [InlineData(ControlProtocol.Commands.Disable)]
    [InlineData(ControlProtocol.Commands.HotspotDiagnose)]
    [InlineData(ControlProtocol.Commands.VodafoneOn)]
    [InlineData(ControlProtocol.Commands.Search)]
    [InlineData(ControlProtocol.Commands.LatencyDeepTest)]
    public void SlowCommandsAreWaitedForAndTheServerNeverGivesUpFirst(string command)
    {
        Assert.True(ControlProtocol.AnswerTimeout(command) >= TimeSpan.FromMinutes(1));
        Assert.True(ControlProtocol.AnswerTimeout(command) < ControlProtocol.CommandTimeout);
    }
}
