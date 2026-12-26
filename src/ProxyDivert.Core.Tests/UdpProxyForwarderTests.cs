using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using ProxyDivert.Core.Engine;
using TqkLibrary.Proxy.Interfaces;
using Xunit;

namespace ProxyDivert.Core.Tests;

// A22: a UDP ASSOCIATE that does not end up in use must still be closed. The control connection to
// the proxy and the UDP socket are open from the moment the source hands the tunnel over, so a
// refusal, a cancellation, or an answer arriving after the forwarder gave up waiting each used to
// leave both open with nobody holding them.
public class UdpProxyForwarderTests
{
    private const uint Pid = 4321;
    private static readonly IPEndPoint Destination = new IPEndPoint(IPAddress.Loopback, 53);

    [Fact]
    public async Task AssociateRefused_ClosesTheTunnel()
    {
        var tunnel = new FakeUdpTunnel(_ => throw new IOException("the proxy refused UDP"));
        await using var forwarder = Forwarder();

        forwarder.Send(Guid.NewGuid(), new FakeUdpProxySource(tunnel), Pid, 5000, Destination, new byte[1], false);

        await tunnel.WaitDisposedAsync();
        Assert.Equal(1, tunnel.Disposals);
    }

    [Fact]
    public async Task AssociateCancelledByDispose_ClosesTheTunnel()
    {
        var tunnel = new FakeUdpTunnel(ct => Task.Delay(Timeout.Infinite, ct));
        var forwarder = Forwarder();

        forwarder.Send(Guid.NewGuid(), new FakeUdpProxySource(tunnel), Pid, 5000, Destination, new byte[1], false);
        await tunnel.Started.WaitAsync(TimeSpan.FromSeconds(10));
        await forwarder.DisposeAsync();

        await tunnel.WaitDisposedAsync();
        Assert.Equal(1, tunnel.Disposals);
    }

    [Fact]
    public async Task AssociateFinishingAfterDispose_ClosesTheTunnel()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Ignores the token, the way a proxy that answers late does.
        var tunnel = new FakeUdpTunnel(_ => release.Task);
        var forwarder = Forwarder();

        forwarder.Send(Guid.NewGuid(), new FakeUdpProxySource(tunnel), Pid, 5000, Destination, new byte[1], false);
        await tunnel.Started.WaitAsync(TimeSpan.FromSeconds(10));
        await forwarder.DisposeAsync();
        release.SetResult();

        await tunnel.WaitDisposedAsync();
        await Task.Delay(100);
        Assert.Equal(1, tunnel.Disposals);
    }

    // HTTPS answer whose only SvcParam is an ech list holding one 0xfe0d config with a 1-byte body.
    private static byte[] HttpsAnswer() => new byte[]
    {
        0x12, 0x34, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0,
        0, 0, 65, 0, 1, 0, 0, 0, 60, 0, 14,
        0, 1, 0, 0, 5, 0, 7, 0, 5, 0xFE, 0x0D, 0, 1, 0xAA,
    };

    [Theory]
    [InlineData(53, Pid, true)]
    [InlineData(53, 999u, false)]   // the filter of the process that asked leaves ECH alone
    [InlineData(5353, Pid, false)]  // not a DNS server's answer
    public async Task TunnelledDnsAnswer_LosesItsEchKeyWhenTheFilterAsks(int serverPort, uint pid, bool stripped)
    {
        var tunnel = new FakeUdpTunnel(_ => Task.CompletedTask);
        var redirector = new FakeProcessRedirector();
        await using var forwarder = new UdpProxyForwarder(
            redirector, p => p == Pid, NullLogger<UdpProxyForwarder>.Instance, CancellationToken.None);

        await RoundTripAsync(forwarder, Guid.NewGuid(), tunnel, pid, serverPort, redirector, replies: 1);

        byte[] expected = HttpsAnswer();
        if (stripped) (expected[32], expected[33]) = (0x0A, 0x0A);
        Assert.Equal(expected, redirector.Injected[0].Payload);
        Assert.Equal((ushort)5000, redirector.Injected[0].Port);
    }

    [Fact]
    public async Task APortTakenOverByAnotherProcess_FollowsTheNewOwnersFilter()
    {
        var tunnel = new FakeUdpTunnel(_ => Task.CompletedTask);
        var redirector = new FakeProcessRedirector();
        Guid outbound = Guid.NewGuid();
        await using var forwarder = new UdpProxyForwarder(
            redirector, p => p == Pid, NullLogger<UdpProxyForwarder>.Instance, CancellationToken.None);

        await RoundTripAsync(forwarder, outbound, tunnel, 999, 53, redirector, replies: 1);
        await RoundTripAsync(forwarder, outbound, tunnel, Pid, 53, redirector, replies: 2);

        Assert.Equal(0xFE, redirector.Injected[0].Payload[32]);
        Assert.Equal(0x0A, redirector.Injected[1].Payload[32]);
    }

    private static async Task RoundTripAsync(
        UdpProxyForwarder forwarder, Guid outbound, FakeUdpTunnel tunnel, uint pid, int serverPort,
        FakeProcessRedirector redirector, int replies)
    {
        var server = new IPEndPoint(IPAddress.Loopback, serverPort);
        var source = new FakeUdpProxySource(tunnel);
        // Datagrams sent before the associate finishes are dropped, as in real use: retry.
        await WaitUntilAsync(() => forwarder.Send(outbound, source, pid, 5000, server, new byte[1], false));
        tunnel.Replies.Writer.TryWrite(new UdpAssociateDatagram(server, HttpsAnswer()));
        await WaitUntilAsync(() => redirector.Injected.Count >= replies);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static UdpProxyForwarder Forwarder()
        => new UdpProxyForwarder(new FakeProcessRedirector(), _ => false, NullLogger<UdpProxyForwarder>.Instance, CancellationToken.None);

    private sealed class FakeUdpProxySource : IProxySource, IUdpCapable
    {
        private readonly FakeUdpTunnel _tunnel;

        public FakeUdpProxySource(FakeUdpTunnel tunnel) => _tunnel = tunnel;

        public bool IsSupportUdp => true;

        public Task<IUdpAssociateSource> GetUdpAssociateSourceAsync(Guid tunnelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IUdpAssociateSource>(_tunnel);

        public Task<IConnectSource> GetConnectSourceAsync(Guid tunnelId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync() => default;
    }

    private sealed class FakeUdpTunnel : IUdpAssociateSource
    {
        private readonly Func<CancellationToken, Task> _associate;
        private readonly TaskCompletionSource _started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposals;

        public Channel<UdpAssociateDatagram> Replies { get; } = Channel.CreateUnbounded<UdpAssociateDatagram>();

        public FakeUdpTunnel(Func<CancellationToken, Task> associate) => _associate = associate;

        public Task Started => _started.Task;

        public int Disposals => Volatile.Read(ref _disposals);

        public IPEndPoint? RelayEndPoint => null;

        public IPEndPoint? LocalEndPoint => null;

        public async Task<IPEndPoint> AssociateAsync(CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _associate(cancellationToken).ConfigureAwait(false);
            return new IPEndPoint(IPAddress.Loopback, 1080);
        }

        public Task SendAsync(IPEndPoint destination, byte[] payload, int offset, int count, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async Task<UdpAssociateDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
            => await Replies.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        public Task<Stream> GetStreamAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task WaitDisposedAsync() => _disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void Dispose()
        {
            Interlocked.Increment(ref _disposals);
            _disposed.TrySetResult();
        }
    }
}
