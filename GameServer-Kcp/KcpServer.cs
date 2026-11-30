using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.Sockets.Kcp;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace GameServerKcp;

/// <summary>
/// ★ [恢复] 一个客户端会话：conv + KCP 实例 + 真实时间戳。
/// 心跳 / 超时 / 校验一律用 <see cref="Now"/> 真实时间，不按「每轮 +2ms」计数。
/// </summary>
internal sealed class ClientKcpSession : IKcpCallback
{
    public readonly int Conv;

    /// <summary>★ [恢复] 与客户端同一类型：SimpleSegManager.Kcp（IL 实证：[Kcp]System.Net.Sockets.Kcp.SimpleSegManager/Kcp）</summary>
    public readonly SimpleSegManager.Kcp Kcp;

    /// <summary>真实时间（每次轮询刷新）。</summary>
    public DateTimeOffset Now;

    /// <summary>登记后的 PlayerID（= conv 字符串）。</summary>
    public string PlayerID = "";

    /// <summary>是否已发过 Hello（type 0）。</summary>
    public bool HelloDone;

    /// <summary>当前远端端点（重连换源端口时更新）。</summary>
    public IPEndPoint Endpoint = null!;

    /// <summary>最近一次收到任何包的真实时间。</summary>
    public DateTimeOffset LastRecv;

    private readonly UdpClient udp;

    public ClientKcpSession(int conv, UdpClient udp)
    {
        Conv = conv;
        this.udp = udp;
        Kcp = new SimpleSegManager.Kcp((uint)conv, this, null);
        ((KcpCore<KcpSegment>)Kcp).NoDelay(1, 10, 2, 1);
    }

    /// <summary>KCP 输出回调：发往本会话当前远端端点。</summary>
    public void Output(IMemoryOwner<byte> buffer, int avalidLength)
    {
        try
        {
            var span = buffer.Memory.Span;
            span = span.Slice(0, avalidLength);
            byte[] data = span.ToArray();
            udp.Send(data, data.Length, Endpoint);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Kcp] 会话 {Conv} 发包失败: {ex.Message}");
        }
        finally
        {
            buffer.Dispose();
        }
    }
}

/// <summary>
/// ★ [恢复] KCP 服务端：UDP 9000 监听 + 会话管理 + 2ms 轮询 + 心跳 + 15Hz 对局步进。
/// </summary>
internal sealed class KcpServer : IDisposable
{
    private const int PollMs = 2;              // ★ 网络轮询 2ms（原 10ms）
    private const double TickSec = 1.0 / 15;  // 逻辑帧 15Hz
    private const double HeartbeatSec = 1.0;  // 空包心跳 1 秒
    private const double CompareSec = 5.0;    // 同步校验 5 秒
    private const double IdleTimeoutSec = 30; // 空闲会话清理

    private readonly ConcurrentDictionary<int, ClientKcpSession> aliveClient = new();
    private readonly ConcurrentDictionary<IPEndPoint, int> endpointConv = new();

    private UdpClient? udp;
    private CancellationTokenSource cts = new();
    private GamePlay? gamePlay;

    private double accumulator;
    private DateTimeOffset lastTick = DateTimeOffset.UtcNow;
    private DateTimeOffset lastHeartbeat = DateTimeOffset.UtcNow;
    private DateTimeOffset lastCompare = DateTimeOffset.UtcNow;

    /// <summary>当前对局（凑满 2 人后创建）。</summary>
    public GamePlay? GamePlay => gamePlay;

    public void Start(int port)
    {
        udp = new UdpClient(port);
        _ = ReceiveLoop();
        new Thread(MainLoop) { IsBackground = true }.Start();
    }

    // ---------- 收包线程 ----------

    private async Task ReceiveLoop()
    {
        while (!cts.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult res = await udp!.ReceiveAsync();
                var buf = res.Buffer;
                IPEndPoint ep = (IPEndPoint)res.RemoteEndPoint!;
                DateTimeOffset now = DateTimeOffset.UtcNow;

                // ★ 裸 UDP ping（1 字节 0x09，不经 KCP）：RTT 探针，原样回 1 字节
                if (buf.Length == 1 && buf[0] == 0x09)
                {
                    await udp.SendAsync(new byte[] { 0x09 }, 1, ep);
                    continue;
                }

                if (buf.Length < 4)
                {
                    continue;
                }

                ClientKcpSession? session = null;
                if (!endpointConv.TryGetValue(ep, out int conv))
                {
                    // ★ 新连接：读首 4 字节为 conv（客户端首包即 KCP 段，conv 在段头）
                    conv = BitConverter.ToInt32(buf, 0);
                    session = new ClientKcpSession(conv, udp);
                    session.Endpoint = ep;
                    session.LastRecv = now;
                    // ★ 重连/重启：同 conv 新源端口 → 按 conv 摘掉旧会话（覆盖）
                    aliveClient[conv] = session;
                    endpointConv[ep] = conv;
                    Console.WriteLine($"[连接] 新会话 conv={conv} ← {ep}");

                    // ★ 重连回房间 PlayerList（客户端 InitHero 清场 + RequestReplay）
                    if (gamePlay != null)
                    {
                        SendPlayerListTo(session);
                    }
                }
                else if (aliveClient.TryGetValue(conv, out session))
                {
                    session.Endpoint = ep;   // 源端口可能变（重连），跟随更新
                    session.LastRecv = now;
                }
                else
                {
                    continue;
                }

                ((KcpCore<KcpSegment>)session.Kcp).Input(buf);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[收包] {ex.Message}");
            }
        }
    }

    // ---------- 主循环（2ms 轮询 + 15Hz 步进 + 心跳 + 校验） ----------

    private void MainLoop()
    {
        while (!cts.IsCancellationRequested)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;

            SessionUpdate(now);

            accumulator += (now - lastTick).TotalSeconds;
            lastTick = now;
            if (accumulator >= TickSec)
            {
                accumulator %= TickSec;
                gamePlay?.Update(this);
            }

            if ((now - lastHeartbeat).TotalSeconds >= HeartbeatSec)
            {
                lastHeartbeat = now;
                Heartbeat(now);
            }

            if ((now - lastCompare).TotalSeconds >= CompareSec)
            {
                lastCompare = now;
                gamePlay?.CompareSync();
            }

            CleanupIdle(now);

            Thread.Sleep(PollMs);
        }
    }

    /// <summary>会话轮询：kcp.Update → kcp.TryRecv → ResolvePackage.Resolve</summary>
    private void SessionUpdate(DateTimeOffset now)
    {
        foreach (var session in aliveClient.Values)
        {
            session.Now = now;
            ((KcpCore<KcpSegment>)session.Kcp).Update(in now);
            while (true)
            {
                var (owner, len) = ((Kcp<KcpSegment>)session.Kcp).TryRecv();
                if (owner == null)
                {
                    break;
                }

                byte[] data = owner.Memory.Span.Slice(0, len).ToArray();
                owner.Dispose();
                ResolvePackage.Resolve(session, data, this);
            }
        }
    }

    /// <summary>空包心跳（mesType 4），每 1 秒一次，客户端 default 分支只刷新「活着」时间戳。</summary>
    private void Heartbeat(DateTimeOffset now)
    {
        var packet = new byte[4];
        packet[0] = 4;   // mesType 4，空 body
        foreach (var session in aliveClient.Values)
        {
            session.Now = now;
            ((KcpCore<KcpSegment>)session.Kcp).Send(packet, null);
        }
    }

    /// <summary>清理长时间无包的会话（真实时间判断，不按轮数）。</summary>
    private void CleanupIdle(DateTimeOffset now)
    {
        foreach (var session in aliveClient.Values)
        {
            if ((now - session.LastRecv).TotalSeconds > IdleTimeoutSec)
            {
                Console.WriteLine($"[断开] conv={session.Conv} 空闲 {(now - session.LastRecv).TotalSeconds:F0}s，移除会话");
                aliveClient.TryRemove(session.Conv, out _);
            }
        }
    }

    // ---------- 发送 ----------

    /// <summary>4 字节小端 mesType + protobuf body</summary>
    public static byte[] Wrap(int mesType, byte[] body)
    {
        byte[] packet = new byte[4 + body.Length];
        packet[0] = (byte)mesType;
        packet[1] = (byte)(mesType >> 8);
        packet[2] = (byte)(mesType >> 16);
        packet[3] = (byte)(mesType >> 24);
        Buffer.BlockCopy(body, 0, packet, 4, body.Length);
        return packet;
    }

    public static byte[] Wrap(int mesType, Google.Protobuf.IMessage body)
        => Wrap(mesType, body.ToByteArray());

    public void Send(ClientKcpSession session, byte[] packet)
        => ((KcpCore<KcpSegment>)session.Kcp).Send(packet, null);

    public void Broadcast(byte[] packet)
    {
        foreach (var session in aliveClient.Values)
        {
            Send(session, packet);
        }
    }

    /// <summary>广播当前房间 PlayerList</summary>
    public void BroadcastPlayerList()
    {
        var list = new PlayerList();
        foreach (var session in aliveClient.Values)
        {
            if (session.HelloDone)
            {
                list.PlayerID.Add(session.PlayerID);
            }
        }

        if (list.PlayerID.Count >= 2)
        {
            Broadcast(Wrap(0, list));
            Console.WriteLine($"[开局] 房间 {string.Join(",", list.PlayerID)} → 广播 PlayerList");
        }
    }

    /// <summary>只发给某个会话（重连回房间）。</summary>
    public void SendPlayerListTo(ClientKcpSession session)
    {
        var list = new PlayerList();
        foreach (var s in aliveClient.Values)
        {
            if (s.HelloDone)
            {
                list.PlayerID.Add(s.PlayerID);
            }
        }

        if (list.PlayerID.Count >= 2)
        {
            Send(session, Wrap(0, list));
        }
    }

    public void BroadcastFrame(Herolist list)
        => Broadcast(Wrap(1, list));

    public void SetGamePlay(GamePlay play) => gamePlay = play;

    /// <summary>type 0 Hello：打日志 + 登记 PlayerID；满 2 人 → 广播 PlayerList + new GamePlay</summary>
    public void OnHello(ClientKcpSession session, string hello)
    {
        Console.WriteLine($"[Hello] conv={session.Conv}: {hello}");
        if (!session.HelloDone)
        {
            session.HelloDone = true;
            session.PlayerID = session.Conv.ToString();
        }

        BroadcastPlayerList();

        if (gamePlay == null && CountHelloed() >= 2)
        {
            gamePlay = new GamePlay();
            Console.WriteLine("[开局] 2 人凑满 → new GamePlay（15Hz 开始步进）");
        }
    }

    private int CountHelloed()
    {
        int n = 0;
        foreach (var s in aliveClient.Values)
        {
            if (s.HelloDone) n++;
        }
        return n;
    }

    public void Dispose()
    {
        cts.Cancel();
        udp?.Dispose();
    }
}
