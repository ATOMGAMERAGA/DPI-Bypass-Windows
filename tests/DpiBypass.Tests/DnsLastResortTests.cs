using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using DpiBypass.Core.Dns;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>A network that closes every encrypted name server must not cost the machine its names.</summary>
public sealed class DnsLastResortTests
{
    private sealed class Providers : HttpMessageHandler
    {
        public bool Silent { get; set; }

        public bool Refuse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Silent) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Refuse) throw new HttpRequestException("closed");

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Answer(await request.Content!.ReadAsByteArrayAsync(cancellationToken))),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
            return response;
        }
    }

    private static byte[] Answer(byte[] query)
    {
        Assert.True(DnsMessage.TryReadQuestion(query, out var question));
        return DnsUdpSizeTests.BuildResponseWithAnswers(question.Name, 1, DnsMessage.GetId(query));
    }

    private static byte[] Query(string name, ushort id = 7) => DnsMessage.BuildQuery(id, name, DnsRecordType.A);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TheNetworksOwnServerAnswersWhenNoProviderDoes(bool silent, bool refuse)
    {
        var providers = new Providers { Silent = silent, Refuse = refuse };
        var asked = 0;
        using var resolver = new DohResolver(transport: providers)
        {
            LastResortDelay = TimeSpan.FromMilliseconds(100),
            LastResort = (query, _) => { asked++; return Task.FromResult<byte[]?>(Answer(query)); },
        };

        var answer = await resolver.QueryAsync(Query("a.example"), CancellationToken.None);

        Assert.NotNull(answer);
        Assert.Equal(7, DnsMessage.GetId(answer));
        Assert.Equal(1, asked);
        Assert.True(resolver.IsUnreachable);
        Assert.Equal(DohResolver.NetworkProvider, resolver.ActiveProvider);
        Assert.All(DnsMessage.ReadAnswers(answer), record => Assert.InRange(record.Ttl, 0u, 1u));

        // Back again: the first one that answers ends it.
        providers.Silent = providers.Refuse = false;
        Assert.NotNull(await resolver.QueryAsync(Query("b.example"), CancellationToken.None));
        Assert.False(resolver.IsUnreachable);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task AProviderThatAnswersIsNeverGoneAround()
    {
        var asked = 0;
        using var resolver = new DohResolver(transport: new Providers())
        {
            LastResort = (query, _) => { asked++; return Task.FromResult<byte[]?>(Answer(query)); },
        };

        Assert.NotNull(await resolver.QueryAsync(Query("a.example"), CancellationToken.None));
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task WithNobodyAtAllThereIsNoAnswer()
    {
        using var resolver = new DohResolver(transport: new Providers { Refuse = true })
        {
            LastResort = (_, _) => Task.FromException<byte[]?>(new InvalidOperationException()),
        };

        Assert.Null(await resolver.QueryAsync(Query("a.example"), CancellationToken.None));
        Assert.False(resolver.IsUnreachable);
    }

    [Fact]
    public async Task AServerThatIsSilentIsPassedOver()
    {
        using var silent = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        silent.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var serving = Task.Run(async () =>
        {
            var got = await server.ReceiveAsync();
            var answer = Answer(got.Buffer);

            // Somebody else's guess first: another ID, so not the answer.
            var forged = answer.ToArray();
            DnsMessage.SetId(forged, (ushort)(DnsMessage.GetId(answer) + 1));
            await server.SendAsync(forged, got.RemoteEndPoint);
            await server.SendAsync(answer, got.RemoteEndPoint);
        });

        var answer = await NetworkDnsClient.AskAsync(
            [(IPEndPoint)silent.LocalEndPoint!, (IPEndPoint)server.Client.LocalEndPoint!], Query("a.example", 0), CancellationToken.None);

        await serving;
        Assert.NotNull(answer);
        Assert.Equal(0, DnsMessage.GetId(answer));
        Assert.NotEmpty(DnsMessage.ReadAddresses(answer));
    }
}
