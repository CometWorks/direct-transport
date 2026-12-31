using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using VRage.GameServices;

namespace Shared.Transport;

// A raw-UDP implementation of the engine's peer-to-peer transport, used in
// place of Steam P2P so clients and dedicated servers can talk without Steam.
//
// The whole engine addresses peers by a single ulong (historically a Steam
// ID). Everything above IMyPeer2Peer is transport-agnostic, so the only job
// here is: map each ulong peer id to a UDP endpoint, deliver opaque byte[]
// payloads per channel, and honour the reliable/unreliable delivery hint.
//
// Reliability, ordering and fragmentation are provided by LiteNetLib. The
// same class serves both roles: a server (dedicated server or lobby host)
// binds and accepts many peers; a client connects to exactly one server. SE frames its own packets (magic
// byte, CRC, splitting) above this layer, so payloads are passed through
// untouched apart from a one-byte channel prefix.
public sealed class UdpPeer2Peer : IMyPeer2Peer, INetEventListener
{
    // One received datagram waiting to be handed to the engine.
    private readonly struct Incoming
    {
        public readonly ulong Sender;
        public readonly byte[] Data;

        public Incoming(ulong sender, byte[] data)
        {
            Sender = sender;
            Data = data;
        }
    }

    private readonly NetManager m_manager;
    private readonly bool m_isServer;

    // Per-channel receive queues, keyed by the engine channel number. The
    // engine drains these from its network thread via IsPacketAvailable /
    // ReadPacket, so they must be thread-safe against the poll thread.
    private readonly ConcurrentDictionary<int, ConcurrentQueue<Incoming>> m_receiveQueues = new();

    // Bidirectional ulong <-> peer mapping. A client has a single entry for
    // the server; a server has one entry per connected client.
    private readonly ConcurrentDictionary<ulong, NetPeer> m_peersById = new();

    // A connected peer sends a ping every second, so one this quiet is gone or cut off. Only such a
    // peer gives way to a new connection with its id: ids aren't verified, and nobody may push out a
    // player who is still there.
    private readonly int m_silentPeerMs;

    // Accept role, poll thread only: joins not answered yet, and the update at which the end of an
    // id's last session was queued for the engine.
    private readonly List<HeldJoin> m_heldJoins = new();
    private readonly Dictionary<ulong, int> m_endingSessions = new();

    // Calls of DispatchEngineEvents, one per engine update.
    private volatile int m_updates;

    // The engine ends a session (MyDedicatedServerBase.ClientLeft) one Invoke after ConnectionFailed,
    // and calls CloseSession with the id. A new connection must not be in the map by then.
    private const int SessionEndUpdates = 3;

    private readonly struct HeldJoin
    {
        public readonly ConnectionRequest Request;
        public readonly ulong ClientId;
        public readonly string ClientName;
        public readonly long Since;

        public HeldJoin(ConnectionRequest request, ulong clientId, string clientName)
        {
            Request = request;
            ClientId = clientId;
            ClientName = clientName;
            Since = Environment.TickCount64;
        }
    }

    private Thread m_pollThread;
    private volatile bool m_running;

    // The server endpoint a client connects to (client role only).
    private IPEndPoint m_serverEndpoint;
    private ulong m_serverId;

    // Signalled once the client's single peer reaches Connected state, so the
    // join can wait for the link before sending the reliable handshake.
    private readonly ManualResetEventSlim m_clientConnected = new(false);

    // Engine events queued for delivery on the engine's update thread. The
    // engine assumes IMyPeer2Peer events arrive there: Steam raises them from
    // SteamAPI.RunCallbacks() inside MySteamService.Update() and EOS routes
    // them through InvokeOnMainThread. The handlers rely on that -
    // MyMultiplayerClient.Peer2Peer_ConnectionFailed tears down the whole
    // session, GUI screens included, synchronously. Raising the events
    // straight from the LiteNetLib poll thread crashed the client with
    // "Thread unsafe access to GUI screens" followed by a render-thread NRE
    // whenever the server dropped the link. DispatchEngineEvents drains this
    // queue; DirectTransport hooks it to IMyGameService.OnUpdate, which fires
    // from MyGameService.Update() on the engine's update thread.
    private readonly ConcurrentQueue<Action> m_engineEvents = new();

    public event Action<ulong> SessionRequest;
    public event Action<ulong, string> ConnectionFailed;

    // Accept role: a peer was accepted, with the name it announced (null if none). Raised on the
    // update thread right after SessionRequest. The lobby host makes it a lobby member from here.
    public event Action<ulong, string> PeerAccepted;

    // Accept role: asked on the poll thread for every connection request; false refuses it. Null
    // accepts everyone, which is what a dedicated server wants.
    public Func<bool> AcceptPeers;

    // Control messages (see ControlChannel), raised on the poll thread in arrival order, before
    // any later packet of the same peer is queued for the engine. Handlers must be thread-safe
    // and hand engine-facing work to Post.
    public event Action<ulong, byte[]> ControlReceived;

    // Engine channel byte reserved for DirectTransport's own messages (the lobby). The engine uses
    // a handful of low channel numbers, so this one never carries game traffic, and a peer that
    // knows nothing about it just never drains the queue.
    public const byte ControlChannel = 0xFF;

    // Run an action on the engine's update thread, in order with the transport's own events.
    public void Post(Action action) => m_engineEvents.Enqueue(action);

    // Drain queued SessionRequest / ConnectionFailed events. Must be called
    // on the engine's update thread; see m_engineEvents.
    public void DispatchEngineEvents()
    {
        m_updates++;
        while (m_engineEvents.TryDequeue(out Action raise))
        {
            try
            {
                raise();
            }
            catch (Exception e)
            {
                DirectTransport.LogError("Engine event handler failed: " + e);
            }
        }
    }

    // The tests shorten the times.
    public UdpPeer2Peer(bool isServer, int disconnectTimeoutMs = 30000, int silentPeerMs = 5000)
    {
        m_isServer = isServer;
        m_silentPeerMs = silentPeerMs;
        m_manager = new NetManager(this)
        {
            UnsyncedEvents = false,
            AutoRecycle = true,
            // A test network can push a lot of small reliable packets during
            // world streaming; keep the disconnect timeout generous so a busy
            // frame does not look like a dropped peer.
            DisconnectTimeout = disconnectTimeoutMs,
            ReconnectDelay = 500,
            // Covers a gateway's held join; see DirectTransport.ConnectTimeoutMs.
            MaxConnectAttempts = 50,
        };
    }

    // --- IMyPeer2Peer scalar/metadata members -----------------------------

    public int MTUSize => 1200;
    public int NetworkUpdateLatency => 2;
    public string DetailedStats => "";
    public IEnumerable<(string Name, double Value)> Stats { get { yield break; } }
    public IEnumerable<(string Client, IEnumerable<(string Stat, double Value)> Stats)> ClientStats
    {
        get { yield break; }
    }

    // SetServer is called by the engine after construction; the role is
    // already fixed here, so this only sanity-checks it.
    public void SetServer(bool server)
    {
        if (server != m_isServer)
            DirectTransport.LogError(
                $"UdpPeer2Peer role mismatch: constructed isServer={m_isServer}, SetServer({server})");
    }

    public void BeginFrameProcessing() { }
    public void EndFrameProcessing() { }
    public void SignalServerJoined() { }

    // --- Lifecycle --------------------------------------------------------

    // Server: bind the UDP socket and start accepting peers.
    public void StartServer(IPEndPoint bind)
    {
        if (m_running)
            return;

        if (!m_manager.Start(bind.Address, IPAddress.IPv6Any, bind.Port))
            throw new InvalidOperationException($"Failed to bind UDP transport to {bind}");

        StartPolling();
        DirectTransport.Log($"UDP transport listening on {bind}");
    }

    // Client: open the local socket (ephemeral port) but do not connect yet.
    public void StartClient()
    {
        if (m_running)
            return;

        if (!m_manager.Start())
            throw new InvalidOperationException("Failed to start UDP transport (client)");

        StartPolling();
        DirectTransport.Log("UDP transport started (client)");
    }

    // Client: true while the link to the server is up (set on Connected, cleared on the poll
    // thread the moment LiteNetLib reports the disconnect, before the engine event is queued).
    public bool ServerLinkUp => !m_isServer && m_serverId != 0uL && m_peersById.ContainsKey(m_serverId);

    // Dial role: from now on address the single peer as id. A lobby client learns the host's id
    // only from the lobby snapshot, after the link is up. Call it on the poll thread (from
    // ControlReceived), so every packet after the snapshot is already tagged with the new id.
    public void SetServerId(ulong id)
    {
        if (m_peersById.TryRemove(m_serverId, out NetPeer peer))
        {
            peer.Tag = id;
            m_peersById[id] = peer;
        }

        m_serverId = id;
    }

    public bool SendControl(ulong remoteUser, byte[] data) =>
        SendPacket(remoteUser, data, data.Length, MyP2PMessageEnum.Reliable, ControlChannel);

    // Client: connect to the server and block until the link is up (or the
    // timeout elapses). Returns true on success. The server id is the ulong
    // the engine will use to address the server.
    public bool ConnectToServer(IPEndPoint endpoint, ulong serverId, ulong localId, string localName, int timeoutMs)
    {
        m_serverEndpoint = endpoint;
        m_serverId = serverId;
        m_clientConnected.Reset();

        // A fresh link must not deliver leftovers of a previous one: on a
        // rejoin after a disconnect the queues may still hold undrained
        // packets from the dead connection, which the new session would
        // misread as its own traffic.
        foreach (var queue in m_receiveQueues.Values)
            while (queue.TryDequeue(out _)) { }

        // Announce our peer id as a ulong; the server reads it back with
        // GetULong() in OnConnectionRequest. These two must use the same wire
        // type: if the client wrote a string here the server's GetULong() would
        // decode the string's bytes into a garbage id, register the peer under
        // it, and later fail to route replication addressed to the real id.
        var writer = new NetDataWriter();
        writer.Put(DirectTransport.ProtocolKey);
        writer.Put(localId);
        // A no-Steam client has no persona the server can look up, so it announces the name it wants to
        // be known by. A plain direct-transport server ignores the trailing field; the Gateway names the
        // player and the identity from it instead of from the numeric client id.
        if (!string.IsNullOrEmpty(localName))
            writer.Put(localName);
        m_manager.Connect(endpoint.Address.ToString(), endpoint.Port, writer);

        DirectTransport.Log($"Connecting to server {endpoint} as {localId}");
        // Also signalled when the attempt ends without a link (refused or out of attempts), so a
        // refusal does not sit out the whole timeout.
        return m_clientConnected.Wait(timeoutMs) && ServerLinkUp;
    }

    private void StartPolling()
    {
        m_running = true;
        m_pollThread = new Thread(PollLoop)
        {
            Name = "DirectTransport-Poll",
            IsBackground = true,
        };
        m_pollThread.Start();
    }

    private long m_nextLiveness;

    private void PollLoop()
    {
        while (m_running)
        {
            try
            {
                m_manager.PollEvents();
                AcceptHeldJoins();
                // Periodic per-peer liveness: diagnoses one-way silence (a remote watchdog sees
                // nothing from us while we still receive) versus mutual socket death.
                long now = Environment.TickCount64;
                if (now >= m_nextLiveness)
                {
                    m_nextLiveness = now + 10000;
                    // Console, not DirectTransport.Log: the SE game log writer can stall minutes into
                    // a session, and this diagnostic must survive to the end of the run.
                    foreach (var pair in m_peersById)
                        Console.WriteLine($"[DirectTransport] UDP liveness peer={pair.Key} state={pair.Value.ConnectionState}"
                            + $" sinceLastMs={pair.Value.TimeSinceLastPacket:F0} ping={pair.Value.Ping}");
                    if (m_peersById.IsEmpty)
                        Console.WriteLine("[DirectTransport] UDP liveness: no peers");
                }
            }
            catch (Exception e)
            {
                DirectTransport.LogError("UDP transport poll error: " + e);
            }

            Thread.Sleep(1);
        }
    }

    // T-0405: tell every peer this side is going, before the process dies. Pulsar replaces the game's exit with
    // Process.Kill() (Legacy Patch_ExitThreadSafe), so without this a quitting client never sends a Disconnect and the
    // server (the cluster gateway) keeps its session - and the player's body in the world - until the 30 s LiteNetLib
    // timeout plus the gateway's own 2-min Timeout. DisconnectPeer sends the Disconnect packet synchronously
    // (NetPeer.Shutdown -> SendRaw); the short wait lets the peer's ShutdownOk arrive, or the packet go out once more
    // on a lossy link, before the kill. Any thread; returns the number of peers told.
    public int Goodbye(int waitMs = 250)
    {
        int told = 0;
        foreach (NetPeer peer in m_peersById.Values)
        {
            try
            {
                m_manager.DisconnectPeer(peer);
                told++;
            }
            catch { }
        }

        long until = Environment.TickCount64 + waitMs;
        while (told > 0 && Environment.TickCount64 < until)
        {
            bool open = false;
            foreach (NetPeer peer in m_peersById.Values)
            {
                if (peer.ConnectionState != ConnectionState.Disconnected)
                    open = true;
            }
            if (!open)
                break;
            Thread.Sleep(5);
        }

        return told;
    }

    public void Stop()
    {
        m_running = false;
        try { m_pollThread?.Join(500); } catch { }
        try { m_manager.Stop(); } catch { }
        m_peersById.Clear();
        // Drop undelivered engine events: firing a stale ConnectionFailed
        // after the transport is gone would tear down whatever session
        // replaced this one.
        while (m_engineEvents.TryDequeue(out _)) { }
    }

    // --- Send / receive ---------------------------------------------------

    public bool SendPacket(ulong remoteUser, byte[] data, int byteCount, MyP2PMessageEnum msgType, int channel)
    {
        if (!m_peersById.TryGetValue(remoteUser, out NetPeer peer) || peer.ConnectionState != ConnectionState.Connected)
            return false;

        bool reliable = msgType == MyP2PMessageEnum.Reliable || msgType == MyP2PMessageEnum.ReliableWithBuffering;
        DeliveryMethod delivery = reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable;

        // Prefix the engine channel so the receiver can re-bucket it. A single
        // reliable-ordered LiteNetLib stream preserves per-channel ordering as
        // a subsequence, which is all the engine requires.
        int total = byteCount + 1;

        // The engine sizes unreliable messages (state sync) up to its reported
        // MTUSize, which can exceed LiteNetLib's per-datagram limit for the
        // link's current MTU. LiteNetLib only fragments the reliable channelled
        // methods; Unreliable/Sequenced throw TooBigPacketException instead. So
        // promote any oversized unreliable packet to a fragmenting reliable-
        // unordered delivery (Steam's unreliable path fragments large payloads
        // too, so the engine legitimately hands us over-MTU unreliable sends).
        // ReliableUnordered keeps these off the ReliableOrdered stream, avoiding
        // head-of-line blocking of the ordered reliable traffic; the engine
        // orders state sync by timestamp regardless of arrival order.
        if (!reliable && total > peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable))
            delivery = DeliveryMethod.ReliableUnordered;

        var writer = new NetDataWriter(true, total);
        writer.Put((byte)channel);
        writer.Put(data, 0, byteCount);
        peer.Send(writer, delivery);
        return true;
    }

    public bool IsPacketAvailable(out uint msgSize, int channel)
    {
        if (m_receiveQueues.TryGetValue(channel, out var queue) && queue.TryPeek(out Incoming next))
        {
            msgSize = (uint)next.Data.Length;
            return true;
        }

        msgSize = 0u;
        return false;
    }

    public bool ReadPacket(byte[] buffer, ref uint dataSize, out ulong remoteUser, int channel)
    {
        if (m_receiveQueues.TryGetValue(channel, out var queue) && queue.TryDequeue(out Incoming next))
        {
            int length = Math.Min(next.Data.Length, buffer.Length);
            Buffer.BlockCopy(next.Data, 0, buffer, 0, length);
            dataSize = (uint)length;
            remoteUser = next.Sender;
            return true;
        }

        dataSize = 0u;
        remoteUser = 0uL;
        return false;
    }

    public bool AcceptSession(ulong remotePeerId) => m_peersById.ContainsKey(remotePeerId);

    public bool CloseSession(ulong remotePeerId)
    {
        if (m_peersById.TryRemove(remotePeerId, out NetPeer peer))
        {
            try { peer.Disconnect(); } catch { }
            return true;
        }

        return false;
    }

    public bool GetSessionState(ulong remoteUser, ref MyP2PSessionState state)
    {
        bool connected = m_peersById.TryGetValue(remoteUser, out NetPeer peer)
            && peer.ConnectionState == ConnectionState.Connected;

        // Consumers (MyMultiplayerClientBase.OnTick) only read ConnectionActive
        // and UsingRelay; the remote IP/port fields are left at their defaults.
        state = default;
        state.ConnectionActive = connected;
        state.UsingRelay = false;
        return connected;
    }

    // --- INetEventListener ------------------------------------------------

    // Server side: authorise an incoming client and read its announced id.
    public void OnConnectionRequest(ConnectionRequest request)
    {
        if (!m_isServer)
        {
            request.Reject();
            return;
        }

        try
        {
            string key = request.Data.GetString();
            if (key != DirectTransport.ProtocolKey)
            {
                DirectTransport.LogError($"Rejected peer {request.RemoteEndPoint}: bad protocol key");
                request.Reject();
                return;
            }

            if (AcceptPeers != null && !AcceptPeers())
            {
                DirectTransport.Log($"Refused peer {request.RemoteEndPoint}: not accepting connections");
                request.Reject();
                return;
            }

            ulong clientId = request.Data.GetULong();
            // Optional trailing field, see ConnectToServer.
            string clientName = request.Data.AvailableBytes > 0 ? request.Data.GetString() : null;

            m_heldJoins.Add(new HeldJoin(request, clientId, clientName));
        }
        catch (Exception e)
        {
            DirectTransport.LogError("OnConnectionRequest failed: " + e);
            request.Reject();
        }
    }

    private void Accept(HeldJoin join)
    {
        ulong clientId = join.ClientId;
        string clientName = join.ClientName;
        NetPeer peer = join.Request.Accept();
        peer.Tag = clientId;
        m_peersById[clientId] = peer;
        DirectTransport.Log($"Accepted client {clientId} from {join.Request.RemoteEndPoint}");

        // Let the engine register the session on its update thread; its
        // handler calls AcceptSession, which we already satisfy via the
        // map above, so the deferred delivery loses nothing. Steam
        // delivers its SessionRequest callback the same way (from
        // RunCallbacks on the update thread, after packets may already
        // be arriving on the network thread).
        m_engineEvents.Enqueue(() => SessionRequest?.Invoke(clientId));
        m_engineEvents.Enqueue(() => PeerAccepted?.Invoke(clientId, clientName));
    }

    // Answers the joins. A player who crashed or lost the link can be back before the old connection
    // times out: that one is closed once it is silent, and the join waits until the engine has ended
    // the old session. If the old connection is still in use, the join is refused.
    private void AcceptHeldJoins()
    {
        for (int i = 0; i < m_heldJoins.Count; i++)
        {
            HeldJoin join = m_heldJoins[i];
            long waited = Environment.TickCount64 - join.Since;
            bool refuse = waited > DirectTransport.ConnectTimeoutMs;
            if (!refuse && m_peersById.TryGetValue(join.ClientId, out NetPeer previous))
            {
                bool silent = previous.TimeSinceLastPacket >= m_silentPeerMs;
                if (silent && previous.ConnectionState == ConnectionState.Connected)
                {
                    // Raises OnPeerDisconnected, which ends the session like any other.
                    DirectTransport.Log($"Client {join.ClientId} connects again: closing its silent connection");
                    m_manager.DisconnectPeer(previous);
                }

                // Not silent after this wait: it has sent something since the join came in.
                refuse = !silent && waited > m_silentPeerMs;
                if (!refuse)
                    continue;
            }
            else if (!refuse && IsSessionEnding(join.ClientId))
            {
                continue;
            }

            m_heldJoins.RemoveAt(i--);
            if (refuse || AcceptPeers != null && !AcceptPeers())
            {
                DirectTransport.Log($"Refused client {join.ClientId} from {join.Request.RemoteEndPoint}");
                join.Request.Reject();
            }
            else
            {
                Accept(join);
            }
        }
    }

    // Whether the engine may not have ended the id's last session yet.
    private bool IsSessionEnding(ulong clientId)
    {
        if (!m_endingSessions.TryGetValue(clientId, out int update))
            return false;
        if (m_updates - update < SessionEndUpdates)
            return true;
        m_endingSessions.Remove(clientId);
        return false;
    }

    public void OnPeerConnected(NetPeer peer)
    {
        if (m_isServer)
            return;

        // Client: the single peer is the server.
        peer.Tag = m_serverId;
        m_peersById[m_serverId] = peer;
        m_clientConnected.Set();
        DirectTransport.Log($"Connected to server {peer.Address} (id {m_serverId})");
    }

    public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        ulong id = peer.Tag is ulong tag ? tag : (m_isServer ? 0uL : m_serverId);
        // Only this peer's own entry: the id may belong to a newer connection already, for example after
        // CloseSession. That one stays, and the engine must not hear that it failed.
        if (
            id != 0uL
            && !((ICollection<KeyValuePair<ulong, NetPeer>>)m_peersById).Remove(new(id, peer))
            && m_peersById.ContainsKey(id)
        )
        {
            DirectTransport.Log($"Earlier connection of peer {id} closed: {disconnectInfo.Reason}");
            return;
        }

        DirectTransport.Log($"Peer {id} disconnected: {disconnectInfo.Reason}");
        if (!m_isServer)
            m_clientConnected.Set();
        if (id != 0uL)
        {
            // Deliver on the engine's update thread. On the client the
            // handler (MyMultiplayerClient.Peer2Peer_ConnectionFailed) raises
            // HostLeft and unloads the session; invoked from this poll thread
            // it corrupts the GUI/render state and crashes the game.
            string reason = disconnectInfo.Reason.ToString();
            if (m_isServer)
                m_endingSessions[id] = m_updates;
            m_engineEvents.Enqueue(() => ConnectionFailed?.Invoke(id, reason));
        }
    }

    public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
    {
        ulong sender = peer.Tag is ulong tag ? tag : (m_isServer ? 0uL : m_serverId);

        int seChannel = reader.GetByte();
        byte[] payload = reader.GetRemainingBytes();

        if (seChannel == ControlChannel)
        {
            try
            {
                ControlReceived?.Invoke(sender, payload);
            }
            catch (Exception e)
            {
                DirectTransport.LogError("Control message handler failed: " + e);
            }
            return;
        }

        var queue = m_receiveQueues.GetOrAdd(seChannel, _ => new ConcurrentQueue<Incoming>());
        queue.Enqueue(new Incoming(sender, payload));
    }

    public void OnNetworkError(IPEndPoint endPoint, SocketError socketError) =>
        DirectTransport.LogError($"UDP socket error from {endPoint}: {socketError}");

    public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) { }

    public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }
}
