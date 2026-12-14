using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Chuanshu;

abstract class ChuanshuProtocolBase(Settings settings, int version) : ProtocolBase(settings)
{
    readonly ConcurrentDictionary<TcpClient, byte> connections = new();
    readonly List<Task> workers = [];
    readonly object lifecycle = new();
    UdpClient? udp;
    TcpListener? listener;
    CancellationToken stopToken;

    public int Version => version;
    public override string Id => $"v{version}";
    public override string Family => "chuanshu";
    public override string DisplayName => $"传书 v{version}";
    public override bool IsEnabled => Config.Flag("network", $"v{version}_enabled");
    public override int DefaultPort => Config.Port(version, "tcp");
    public int UdpPort => Config.Port(version, "udp");
    public override string EndpointSummary() => $"UDP {UdpPort} / TCP {DefaultPort}";

    public override void Start(IProtocolHost host, IPAddress bindAddress, CancellationToken ct)
    {
        Host = host;
        stopToken = ct;

        var sock = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        if (OperatingSystem.IsWindows())
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            try { sock.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, [0, 0, 0, 0], null); } catch { }
        }
        try
        {
            sock.Client.Bind(new IPEndPoint(bindAddress, UdpPort));
            udp = sock;
            lock (lifecycle) workers.Add(Task.Run(() => ReceiveHelloAsync(sock, ct)));
        }
        catch (SocketException ex)
        {
            sock.Dispose();
            host.Notify($"{Id} UDP {UdpPort} · {ex.Message}");
        }

        var server = new TcpListener(bindAddress, DefaultPort);
        try
        {
            server.Start();
            listener = server;
            lock (lifecycle) workers.Add(Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await server.AcceptTcpClientAsync(ct);
                    lock (lifecycle)
                    {
                        if (ct.IsCancellationRequested) { client.Dispose(); break; }
                        connections.TryAdd(client, 0);
                        workers.RemoveAll(t => t.IsCompleted);
                        workers.Add(Task.Run(() => ReceiveTcp(client)));
                    }
                }
            }));
        }
        catch (SocketException ex)
        {
            server.Stop();
            host.Notify($"{Id} TCP {DefaultPort} · {ex.Message}");
        }
    }

    async Task ReceiveHelloAsync(UdpClient sock, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try { packet = await sock.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) when (!ct.IsCancellationRequested)
            {
                if (ex.SocketErrorCode != SocketError.ConnectionReset)
                    try { await Task.Delay(50, ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            if (packet.Buffer.Length < 2) continue;
            var parts = Encoding.UTF8.GetString(packet.Buffer, 1, packet.Buffer.Length - 1)
                .Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int type = packet.Buffer[0];
            if (parts.Length < (version == 2 && type == 4 ? 2 : version == 1 ? 5 : 6) || parts[0] != "kylin-ipmsg")
                continue;
            var key = parts[version == 1 ? 3 : 1];
            if (key == (version == 1 ? Config.Mac : Config.Uuid)) continue;
            if (type == (version == 1 ? 3 : 4))
            {
                Host?.MarkOffline(Id, key);
                continue;
            }
            if (type != 1 && !(version == 1 && type == 2)) continue;
            var ip = packet.RemoteEndPoint.Address.ToString();
            int port = DefaultPort;
            if (version == 2 && (!int.TryParse(parts[3], out port) || port is < 1 or > 65535)) continue;
            var appId = version == 2 ? key : "";
            var peer = Host!.Remember(new(
                Id, key, parts[version == 1 ? 1 : 4], ip, port,
                parts[version == 1 ? 4 : 5], version == 1 ? parts[2] : "",
                Family: Family, AppId: appId));
            if (version == 2 && IPAddress.TryParse(parts[2], out var advertised) &&
                advertised.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(advertised) && !advertised.Equals(IPAddress.Any) && parts[2] != ip)
            {
                Host.Remember(peer with { Ip = parts[2] });
            }
            if (version == 1 && type == 1 && Config.Flag("network", "unicast_hello"))
                SendHello(packet.RemoteEndPoint, 2);
        }
    }

    void SendHello(IPEndPoint endpoint, byte type)
    {
        try
        {
            using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            route.EnableBroadcast = true;
            route.Connect(endpoint);
            var ip = ((IPEndPoint)route.LocalEndPoint!).Address;
            var sig = version == 1
                ? Config.Signature
                : type == 4
                    ? $"kylin-ipmsg {Config.Uuid}"
                    : $"kylin-ipmsg {Config.Uuid} {ip} {DefaultPort} {Config.Name} {Config.Platform}";
            byte[] packet = [type, .. Encoding.UTF8.GetBytes(sig)];
            if (udp != null) udp.Send(packet, endpoint);
            else route.Send(packet);
        }
        catch (SocketException ex)
        {
            Host?.Notify(ex.Message);
        }
    }

    public override void Announce(IEnumerable<IPEndPoint> targets, bool goodbye = false)
    {
        if (goodbye && udp == null) return;
        byte type = (byte)(goodbye ? (version == 1 ? 3 : 4) : 1);
        foreach (var ep in targets)
            SendHello(new IPEndPoint(ep.Address, ep.Port == 0 ? UdpPort : ep.Port), type);
    }

    void ReceiveTcp(TcpClient client)
    {
        try
        {
            using var wire = new Wire(Host!, client, version);
            wire.Receive();
        }
        catch (EndOfStreamException) { }
        catch (Exception e) when (!stopToken.IsCancellationRequested)
        {
            Host?.Notify(e.Message);
        }
        finally
        {
            connections.TryRemove(client, out _);
            client.Dispose();
        }
    }

    public override async Task SendAsync(Peer peer, string? text, string[] paths, CancellationToken ct)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        if (Config.Flag("network", "unicast_hello"))
            SendHello(new IPEndPoint(IPAddress.Parse(peer.Ip), UdpPort), 1);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Config.Number("transfer", "connect_timeout", 8)));
        await client.ConnectAsync(peer.Ip, peer.Port > 0 ? peer.Port : DefaultPort, timeout.Token);

        if (peer.Key.StartsWith("ip:", StringComparison.Ordinal))
            peer = Host!.Remember(peer);

        using var registration = ct.Register(client.Dispose);
        await Task.Run(() =>
        {
            using var wire = new Wire(Host!, client, version);
            wire.Send(peer, text, paths);
        }, ct);
    }

    public override void Dispose()
    {
        listener?.Stop();
        udp?.Dispose();
        Task[] pending;
        lock (lifecycle)
        {
            foreach (var c in connections.Keys) c.Dispose();
            pending = workers.ToArray();
        }
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
    }
}

sealed class ChuanshuV1Protocol(Settings settings) : ChuanshuProtocolBase(settings, 1)
{
    public override int Priority => 10;
}

sealed class ChuanshuV2Protocol(Settings settings) : ChuanshuProtocolBase(settings, 2)
{
    public override int Priority => 20;
}
