using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using Shared.Transport;
using VRage.GameServices;
using Xunit;

namespace DirectTransport.Tests;

// A player who comes back while the server still holds the old connection (SE-3384), with short timeouts.
public sealed class RejoinTests : IDisposable
{
    private const ulong Id = 76561190000000001;
    private const int DisconnectTimeoutMs = 3000;
    private const int SilentPeerMs = 1500;

    private readonly UdpPeer2Peer m_server = new(true, DisconnectTimeoutMs, SilentPeerMs);
    private readonly ConcurrentQueue<string> m_events = new();
    private readonly int m_port;
    private readonly Timer m_updates;

    public RejoinTests()
    {
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            m_port = ((IPEndPoint)probe.Client.LocalEndPoint).Port;
        m_server.SessionRequest += id => m_events.Enqueue("join");
        m_server.ConnectionFailed += (id, _) =>
        {
            m_events.Enqueue("left");
            // As the dedicated server does when a client left.
            m_server.CloseSession(id);
        };
        m_server.StartServer(new IPEndPoint(IPAddress.Loopback, m_port));
        // The engine's update thread.
        m_updates = new Timer(
            _ =>
            {
                lock (m_events)
                    m_server.DispatchEngineEvents();
            },
            null,
            0,
            16
        );
    }

    public void Dispose()
    {
        m_updates.Dispose();
        m_server.Stop();
    }

    // A game client on the wire. Kill() stops it without a word, like a crash.
    private sealed class Client : IDisposable
    {
        private readonly EventBasedNetListener m_listener = new();
        private readonly NetManager m_manager;
        private readonly NetPeer m_peer;
        private readonly Timer m_poll;

        public Client(int port)
        {
            m_manager = new NetManager(m_listener)
            {
                ReconnectDelay = 100,
                MaxConnectAttempts = 100,
                DisconnectTimeout = 30000,
            };
            m_manager.Start();
            var hello = new NetDataWriter();
            hello.Put(Shared.Transport.DirectTransport.ProtocolKey);
            hello.Put(Id);
            m_peer = m_manager.Connect("127.0.0.1", port, hello);
            m_poll = new Timer(
                _ =>
                {
                    lock (m_listener)
                        m_manager.PollEvents();
                },
                null,
                0,
                15
            );
        }

        public bool Connected => m_peer.ConnectionState == ConnectionState.Connected;
        public bool Refused => m_peer.ConnectionState == ConnectionState.Disconnected;

        public void Kill() => m_manager.Stop(false);

        public void Dispose()
        {
            m_poll.Dispose();
            m_manager.Stop(false);
        }
    }

    private static bool Wait(Func<bool> condition, int ms = 8000) =>
        SpinWait.SpinUntil(condition, ms);

    private bool ServerReaches() =>
        m_server.SendPacket(Id, new byte[1], 1, MyP2PMessageEnum.Reliable, 0);

    [Theory]
    [InlineData(0)]
    [InlineData(SilentPeerMs + 500)]
    public void RejoinAfterCrashStaysConnected(int backAfterMs)
    {
        using var first = new Client(m_port);
        Assert.True(Wait(() => first.Connected));
        first.Kill();
        Thread.Sleep(backAfterMs);

        using var second = new Client(m_port);
        Assert.True(Wait(() => second.Connected));
        // Past the timeout of the first connection.
        Thread.Sleep(DisconnectTimeoutMs + 1500);

        Assert.True(second.Connected);
        Assert.True(ServerReaches());
        Assert.Equal(["join", "left", "join"], m_events.ToArray());
    }

    [Fact]
    public void ConnectedPlayerCannotBePushedOut()
    {
        using var player = new Client(m_port);
        Assert.True(Wait(() => player.Connected));

        using var intruder = new Client(m_port);
        Assert.True(Wait(() => intruder.Refused));

        Assert.True(player.Connected);
        Assert.True(ServerReaches());
        Assert.Equal(["join"], m_events.ToArray());
    }

    [Fact]
    public void RejoinAfterServerClosedTheSession()
    {
        using var first = new Client(m_port);
        Assert.True(Wait(() => first.Connected));
        m_server.CloseSession(Id);

        using var second = new Client(m_port);
        Assert.True(Wait(() => second.Connected));
        Thread.Sleep(1000);

        Assert.True(second.Connected);
        Assert.True(ServerReaches());
        Assert.Equal("join", m_events.Last());
    }
}
