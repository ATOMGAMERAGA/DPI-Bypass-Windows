using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DpiBypass.Core.Dns;
using DpiBypass.Core.Engine;
using DpiBypass.Core.Net;
using DpiBypass.Core.Startup;
using DpiBypass.Core.Vodafone;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>The copy that the Microsoft Store installs has to leave nothing behind.</summary>
[Collection("driver")]
public sealed class StoreEditionTests
{
    private static readonly byte[] Question = DnsMessage.BuildQuery(0x1234, "discord.com", DnsRecordType.A);

    [Fact]
    public void AnOrdinaryFolderIsNotAStoreCopy() => Assert.False(StoreEdition.IsCurrent);

    [Fact]
    public void ItsOwnListNamesOnlySitesTheStoreWouldList()
    {
        Assert.Subset(BlockedSiteCatalog.Other.ToHashSet(), BlockedSiteCatalog.InStore.ToHashSet());
        Assert.Equal(5, BlockedSiteCatalog.InStore.Length);
        Assert.Contains("1337x.to", BlockedSiteCatalog.All);
    }

    [Fact]
    public async Task TheVodafoneModeWritesNothingToTheAdapter()
    {
        using var untouched = new NativeHopLimit(new UntouchedHopLimitBackend());
        Assert.False(untouched.ChangesAdapters);
        await untouched.Set(7, 65);
        Assert.Equal((0, (byte)0), untouched.Applied);
        await untouched.Reassert();
        await untouched.Clear();
        Assert.Equal((0, (byte)0), untouched.Applied);
    }

    [Fact]
    public void TheStoreCopySaysWhatTheVodafoneModeMayBreak()
    {
        var page = File.ReadAllText(RepoFiles.MainWindowXaml);
        var said = page.IndexOf("operatörünle sözleşmene aykırı olabilir", StringComparison.Ordinal);
        Assert.InRange(said, page.IndexOf("x:Name=\"VodafoneSection\"", StringComparison.Ordinal), page.Length);
        Assert.Contains("IsStoreEdition", page[(said - 400)..said], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"\??\C:\Program Files\WindowsApps\Atom_1_x64\WinDivert64.sys", true)]
    [InlineData(@"\??\c:\program files\windowsapps\ATOM_1_X64\WinDivert64.sys", true)]
    [InlineData(@"\??\C:\Program Files\WindowsApps\Atom_1_x64_other\WinDivert64.sys", false)]
    [InlineData(@"\??\C:\Tools\GoodbyeDPI\WinDivert64.sys", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyItsOwnDriverIsStopped(string? imagePath, bool ours)
        => Assert.Equal(ours, StoreDriver.IsOurs(imagePath, @"C:\Program Files\WindowsApps\Atom_1_x64\"));

    [Theory]
    [InlineData("192.168.1.50", "192.168.1.1")]
    [InlineData("2001:db8::50", "2001:db8::1")]
    public void TheAnswerLooksLikeItCameFromTheServerThatWasAsked(string client, string server)
    {
        var packet = Udp(client, server, 51515, 53, Question);

        Assert.True(DnsDivert.TryReadQuestion(packet, out var question, out var port));
        Assert.Equal(Question, question);
        Assert.Equal(51515, port);

        byte[] answer = [1, 2, 3, 4, 5];
        Assert.Equal(Udp(server, client, 53, 51515, answer), DnsDivert.BuildReply(packet, answer));
    }

    [Fact]
    public void WhatIsNotAQuestionIsLeftAlone()
    {
        Assert.False(DnsDivert.TryReadQuestion(Udp("10.0.0.2", "10.0.0.1", 5000, 443, Question), out _, out _));
        Assert.False(DnsDivert.TryReadQuestion(Udp("10.0.0.2", "10.0.0.1", 5000, 53, [1, 2, 3]), out _, out _));

        // Says it is longer than what arrived.
        var cut = Udp("10.0.0.2", "10.0.0.1", 5000, 53, Question);
        BinaryPrimitives.WriteUInt16BigEndian(cut.AsSpan(24), 500);
        Assert.False(DnsDivert.TryReadQuestion(cut, out _, out _));
        Assert.False(DnsDivert.TryReadQuestion([], out _, out _));
    }

    /// <summary>The real driver and Windows' own sockets: a server that does not exist answers.</summary>
    [Theory]
    [InlineData("192.0.2.53")]
    public void AQuestionToADeadServerIsAnswered(string server)
    {
        if (Environment.GetEnvironmentVariable("DPIBYPASS_DRIVER_TESTS") is null) return;

        var asked = new List<byte[]>();
        using var divert = new DnsDivert((question, _) =>
        {
            lock (asked) asked.Add(question);
            var reply = question.ToArray();
            reply[2] |= 0x80;
            return Task.FromResult<byte[]?>(reply);
        });
        divert.Start();

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 5000 };
        socket.Connect(new IPEndPoint(IPAddress.Parse(server), 53));
        socket.Send(Question);
        var buffer = new byte[512];
        var length = socket.Receive(buffer);

        Assert.Equal(Question.Length, length);
        Assert.Equal(0x12, buffer[0]);
        Assert.Equal(0x80, buffer[2] & 0x80);
        lock (asked) Assert.Contains(asked, question => question.AsSpan().SequenceEqual(Question));

        // Our own last resort goes out untouched, and nobody answers it there.
        DnsDivert.OwnQuestions.Add(((IPEndPoint)socket.LocalEndPoint!).Port);
        try
        {
            socket.ReceiveTimeout = 1500;
            socket.Send(Question);
            Assert.Throws<SocketException>(() => socket.Receive(buffer));
        }
        finally
        {
            DnsDivert.OwnQuestions.Remove(((IPEndPoint)socket.LocalEndPoint!).Port);
        }
    }

    private static byte[] Udp(string from, string to, ushort fromPort, ushort toPort, byte[] payload)
    {
        var source = IPAddress.Parse(from).GetAddressBytes();
        var header = source.Length == 16 ? 40 : 20;
        var packet = new byte[header + 8 + payload.Length];
        if (header == 40)
        {
            packet[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)(8 + payload.Length));
            packet[6] = TcpIpPacket.ProtocolUdp;
            packet[7] = 64;
        }
        else
        {
            packet[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
            packet[8] = 64;
            packet[9] = TcpIpPacket.ProtocolUdp;
        }
        source.CopyTo(packet, header == 40 ? 8 : 12);
        IPAddress.Parse(to).GetAddressBytes().CopyTo(packet, header == 40 ? 24 : 16);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(header), fromPort);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(header + 2), toPort);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(header + 4), (ushort)(8 + payload.Length));
        payload.CopyTo(packet, header + 8);
        return packet;
    }
}
