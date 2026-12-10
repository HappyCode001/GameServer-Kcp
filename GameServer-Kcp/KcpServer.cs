using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.Sockets.Kcp;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace GameServerKcp;

/// <summary>
/// 一个客户端会话：conv + KCP 实例 + 真实时间戳；心跳/超时/校验统一用 <see cref="Now"/>。
/// </summary>
internal sealed class ClientKcpSession : IKcpCallback
{
    public readonly int Conv;

    /// <summary>与客户端同一类型：SimpleSegManager.Kcp</summary>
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

    /// <summary>发包失败日志节流（对端已关闭时每个帧都会失败，不能逐条打）。</summary>
    private static DateTimeOffset lastSendErrorLog = DateTimeOffset.MinValue;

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
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if ((now - lastSendErrorLog).TotalSeconds >= 5)
            {
                lastSendErrorLog = now;
                Log.Tag(LogTag.Error, $"会话 {Conv} 发包失败：{ex.Message}");
            }
        }
        finally
        {
            buffer.Dispose();
        }
    }
}

/// <summary>
/// KCP 服务端：UDP 监听 + 会话管理 + 2ms 轮询 + 心跳 + 15Hz 对局步进。
/// 只在连接/开局/断开/异常/状态行打印，帧级细节不刷屏。
/// </summary>
internal sealed class KcpServer : IDisposable
{
    private const int PollMs = 2;                 // 网络轮询间隔
    private const double TickSec = 1.0 / 15;      // 逻辑帧 15Hz
    private const double HeartbeatSec = 1.0;      // 空包心跳 1 秒
    private const double CompareSec = 5.0;        // 同步校验 5 秒
    private const double IdleTimeoutSec = 5;      // 空闲会话清理（5s：关掉的客户端尽快退出会话表，在线数才能归零）
    private const double StatusSec = 5.0;         // 状态行间隔
    private const double ReplayLogSec = 2.0;      // 同一会话的追帧日志最短间隔
    private const double ErrorLogSec = 5.0;       // 收包异常日志最短间隔

    private readonly ConcurrentDictionary<int, ClientKcpSession> aliveClient = new();
    private readonly ConcurrentDictionary<IPEndPoint, int> endpointConv = new();

    /// <summary>每个会话最近一次打印追帧日志的时间（防止追帧请求刷屏）。</summary>
    private readonly ConcurrentDictionary<int, DateTimeOffset> lastReplayLog = new();

    private UdpClient? udp;
    private CancellationTokenSource cts = new();
    private GamePlay? gamePlay;

    private double accumulator;
    private DateTimeOffset lastTick = DateTimeOffset.UtcNow;
    private DateTimeOffset lastHeartbeat = DateTimeOffset.UtcNow;
    private DateTimeOffset lastCompare = DateTimeOffset.UtcNow;
    private DateTimeOffset lastStatus = DateTimeOffset.UtcNow;
    private DateTimeOffset lastErrorLog = DateTimeOffset.MinValue;

    private long replayRequests;
    private long recvErrors;

    /// <summary>当前对局（凑满 2 人后创建）。</summary>
    public GamePlay? GamePlay => gamePlay;

    public void Start(int port)
    {
        udp = new UdpClient(port);
        Log.Tag(LogTag.Info, $"监听 UDP {port} | 逻辑帧 15Hz | 心跳 1s | 同步校验 5s | 空闲清理 30s");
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

                // 裸 UDP ping 探针：1 字节 0x09，不经 KCP，原样回包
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
                    // 新连接：首 4 字节即 conv（客户端首包就是 KCP 段）
                    conv = BitConverter.ToInt32(buf, 0);
                    session = new ClientKcpSession(conv, udp);
                    session.Endpoint = ep;
                    session.LastRecv = now;

                    // 同 conv 新源端口视为重连：摘掉旧会话
                    if (aliveClient.TryRemove(conv, out ClientKcpSession? old))
                    {
                        endpointConv.TryRemove(old.Endpoint, out _);
                        Log.Tag(LogTag.Drop, $"会话 conv={conv} 被新连接替换（旧端点 {old.Endpoint} → {ep}）");
                    }

                    aliveClient[conv] = session;
                    endpointConv[ep] = conv;
                    Log.Tag(LogTag.Connect, $"新会话 conv={conv} ← {ep}");
                }
                else if (aliveClient.TryGetValue(conv, out session))
                {
                    session.Endpoint = ep;   // 源端口可能变（重连），跟随更新
                    session.LastRecv = now;
                }
                else
                {
                    // 会话已清理但端点映射还在：清掉映射，允许它下次按新会话重新登记
                    endpointConv.TryRemove(ep, out _);
                    continue;
                }

                ((KcpCore<KcpSegment>)session.Kcp).Input(buf);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset
                                              or SocketError.ConnectionRefused
                                              or SocketError.NetworkReset)
            {
                // Windows 的 UDP 特性：往已关闭的对端发包会收到 ICMP 端口不可达，
                // 下一次 Receive 抛 10054。属于正常现象，静默丢弃，绝不逐条打印。
                continue;
            }
            catch (Exception ex)
            {
                recvErrors++;
                if ((DateTimeOffset.UtcNow - lastErrorLog).TotalSeconds >= ErrorLogSec)
                {
                    lastErrorLog = DateTimeOffset.UtcNow;
                    Log.Tag(LogTag.Error, $"收包异常（累计 {recvErrors} 次）：{ex.Message}");
                }
            }
        }
    }

    // ---------- 主循环（2ms 轮询 + 15Hz 步进 + 心跳 + 校验 + 状态行） ----------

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

            if ((now - lastStatus).TotalSeconds >= StatusSec)
            {
                lastStatus = now;
                // 没人、也没对局时不打状态行，避免挂机时空刷屏
                if (!aliveClient.IsEmpty || gamePlay != null)
                {
                    PrintStatus();
                }
            }

            CleanupIdle(now);

            // 在线会话归零即结束房间：丢弃整局；下次 Hello 时自动开新局，进程不用重启。
            if (gamePlay != null && aliveClient.IsEmpty)
            {
                gamePlay = null;
                Log.Tag(LogTag.Room, "在线归零，房间结束（等待新玩家）");
            }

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
                aliveClient.TryRemove(session.Conv, out _);
                endpointConv.TryRemove(session.Endpoint, out _);
                lastReplayLog.TryRemove(session.Conv, out _);
                Log.Tag(LogTag.Drop, $"会话 conv={session.Conv} 空闲 {(now - session.LastRecv).TotalSeconds:F0}s，已移除");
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

    /// <summary>type 0 Hello：登记 PlayerID；满 2 人 → 广播 PlayerList + new GamePlay</summary>
    public void OnHello(ClientKcpSession session, string hello)
    {
        if (!session.HelloDone)
        {
            session.HelloDone = true;
            session.PlayerID = session.Conv.ToString();
            Log.Tag(LogTag.Hello, $"握手成功 conv={session.Conv}（{CountHelloed()}/2）");
            if (CountHelloed() < 2)
            {
                Log.Tag(LogTag.Room, $"等待玩家（{CountHelloed()}/2）");
            }
        }

        BroadcastPlayerList();

        if (gamePlay == null && CountHelloed() >= 2)
        {
            Log.Tag(LogTag.Room, $"房间开启（{CountHelloed()}/2）：{RoomPlayers()}");
            gamePlay = new GamePlay();
            Log.Tag(LogTag.Start, "逻辑帧 15Hz 步进开始");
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

    /// <summary>已握手的玩家列表（排序后用于日志）。</summary>
    private string RoomPlayers()
    {
        var ids = new List<string>();
        foreach (var s in aliveClient.Values)
        {
            if (s.HelloDone) ids.Add(s.PlayerID);
        }
        ids.Sort(StringComparer.Ordinal);
        return string.Join(",", ids);
    }

    // ---------- 日志辅助（高频事件节流） ----------

    /// <summary>记录一次追帧请求（状态行里累计）。</summary>
    public void CountReplay() => Interlocked.Increment(ref replayRequests);

    /// <summary>追帧成功日志：同一会话 2 秒内只打一条。</summary>
    public void LogReplay(int conv, int fromFrame, FrameBatch batch)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (lastReplayLog.TryGetValue(conv, out DateTimeOffset last) && (now - last).TotalSeconds < ReplayLogSec)
        {
            return;
        }
        lastReplayLog[conv] = now;

        int first = (batch.Frames.Count > 0 && batch.Frames[0].Players.Count > 0) ? batch.Frames[0].Players[0].FrameID : -1;
        int lastFrame = (batch.Frames.Count > 0 && batch.Frames[^1].Players.Count > 0) ? batch.Frames[^1].Players[0].FrameID : -1;
        string snapshot = (batch.Snapshot == null) ? "无快照" : $"快照帧 {batch.Snapshot.Frame}";
        Log.Tag(LogTag.Replay, $"追帧 conv={conv}：本地帧 {fromFrame} → 回放 {first}..{lastFrame}（{batch.Frames.Count} 帧，{snapshot}，服务端帧 {batch.ServerFrame}）");
    }

    /// <summary>没有可用帧的追帧请求：同一会话 2 秒内只打一条。</summary>
    public void LogReplayMiss(int conv, int fromFrame)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (lastReplayLog.TryGetValue(conv, out DateTimeOffset last) && (now - last).TotalSeconds < ReplayLogSec)
        {
            return;
        }
        lastReplayLog[conv] = now;
        Log.Tag(LogTag.Replay, $"追帧 conv={conv}：本地帧 {fromFrame} 暂无可用帧");
    }

    /// <summary>每 5 秒一条状态行，替代逐帧打印。</summary>
    private void PrintStatus()
    {
        string frame = (gamePlay != null) ? gamePlay.ServerFrame.ToString() : "0";
        string inputs = gamePlay?.InputSummary() ?? "-";
        string sync = gamePlay?.SyncSummary() ?? "-";
        string snapshots = (gamePlay != null) ? gamePlay.SnapshotCount.ToString() : "0";
        Log.Tag(LogTag.Frame, $"帧 {frame} | 在线 {aliveClient.Count} | 输入 {inputs} | 追帧 {Interlocked.Read(ref replayRequests)} | 快照 {snapshots} | {sync}");
    }

    public void Dispose()
    {
        cts.Cancel();
        udp?.Dispose();
        Log.Tag(LogTag.Info, "服务端已停止");
    }
}
