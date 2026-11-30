using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace GameServerKcp;

/// <summary>
/// ★ [恢复] 一局：15Hz 步进（输入队列「合并」不「限量」）、整局帧历史、
/// 每玩家最近关键帧、SyncCheck 缓存。
/// </summary>
internal sealed class GamePlay
{
    private const int MaxCarryFrames = 8;   // 空队列沿用上一条输入的上限帧数

    /// <summary>玩家 → 输入队列（type 1 入队）</summary>
    private readonly Dictionary<int, ConcurrentQueue<HeroPosition>> inputQueues = new();

    /// <summary>玩家 → 最近合并出的输入（队列为空时沿用）</summary>
    private readonly Dictionary<int, HeroPosition> lastInput = new();

    /// <summary>玩家 → 最近一次 SyncCheck（frame, hash）</summary>
    private readonly Dictionary<int, (int frame, int hash)> latestSync = new();

    /// <summary>整局帧历史：frameId → Herolist（保留整局，不截断，供追帧增量）</summary>
    private readonly SortedDictionary<int, Herolist> frameHistory = new();

    /// <summary>玩家 → 最近一次 StateSnapshot 关键帧</summary>
    private readonly Dictionary<int, StateSnapshot> snapshots = new();

    private int serverFrame;

    public int ServerFrame => serverFrame;

    public void EnqueueInput(int player, HeroPosition pos)
    {
        if (!inputQueues.TryGetValue(player, out var q))
        {
            q = new ConcurrentQueue<HeroPosition>();
            inputQueues[player] = q;
        }
        q.Enqueue(pos);
    }

    public void OnStateSnapshot(int player, StateSnapshot snap)
        => snapshots[player] = snap;

    public void RecordSync(int player, int frame, int hash)
        => latestSync[player] = (frame, hash);

    /// <summary>15Hz 步进：TakeLatest() 合并队列 → Herolist → 广播</summary>
    public void Update(KcpServer server)
    {
        serverFrame++;
        var list = new Herolist();
        foreach (int player in inputQueues.Keys.ToList())
        {
            HeroPosition frame = TakeLatest(player);
            list.Players.Add(frame);
        }

        frameHistory[serverFrame] = list;
        server.BroadcastFrame(list);
    }

    /// <summary>
    /// ★ [恢复] 输入队列必须「合并」而不是「限量」：一次取空——
    /// 移动量取最新、Attack/Skill 按位或、队列空时沿用上一条（最多 8 帧，ClientMs=0）。
    /// step() 只改写 FrameID，其余字段（ClientMs 等）原样透传进广播帧。
    /// </summary>
    private HeroPosition TakeLatest(int player)
    {
        if (inputQueues.TryGetValue(player, out var q))
        {
            HeroPosition? latest = null;
            bool attack = false, skill = false;
            while (q.TryDequeue(out var p))
            {
                latest = p;
                attack |= p.Attack;
                skill |= p.Skill;
            }

            if (latest != null)
            {
                latest.Attack = attack;
                latest.Skill = skill;
                latest.FrameID = serverFrame;
                latest.Player = player;
                lastInput[player] = latest;
                return latest;
            }
        }

        // 队列空：沿用上一条（最多 8 帧，ClientMs=0 占位帧，客户端跳过不算子延迟）
        if (lastInput.TryGetValue(player, out var last) && serverFrame - last.FrameID <= MaxCarryFrames)
        {
            var carry = new HeroPosition
            {
                FrameID = serverFrame,
                Player = player,
                Vertical = last.Vertical,
                Horizental = last.Horizental,
                Rotation = last.Rotation,
                Attack = last.Attack,
                Skill = last.Skill,
                ClientMs = 0
            };
            lastInput[player] = carry;
            return carry;
        }

        // 超过 8 帧无输入：零输入帧（英雄停），保证确定性
        var zero = new HeroPosition { FrameID = serverFrame, Player = player };
        lastInput[player] = zero;
        return zero;
    }

    /// <summary>
    /// ★ [恢复] 追帧：取「对端」最新关键帧（须 frame > fromFrame 且 Heroes.Count >= 2），
    /// 之后 frameHistory 里 > 关键帧的增量按帧号升序装批（每批 ≤100 帧）。
    /// </summary>
    public FrameBatch? FindKeyframe(int fromFrame, int requester)
    {
        StateSnapshot? key = null;
        foreach (var (player, snap) in snapshots)
        {
            if (player == requester) continue;
            if (snap.Heroes.Count < 2) continue;
            if (snap.Frame <= fromFrame) continue;
            if (key == null || snap.Frame > key.Frame) key = snap;
        }

        if (key == null)
        {
            return null;
        }

        var batch = new FrameBatch
        {
            ServerFrame = serverFrame,
            FromFrame = fromFrame,
            Snapshot = key
        };

        foreach (var (f, list) in frameHistory)
        {
            if (f <= key.Frame) continue;
            batch.Frames.Add(list);
            if (batch.Frames.Count >= 100) break;
        }

        return batch;
    }

    /// <summary>
    /// ★ [恢复] 同步校验（每 5 秒）：比对双方最新 SyncCheck 帧——
    /// 帧号不同则打印跳过；否则比对 hash，打印 一致 / 不一致！不同步。
    /// </summary>
    public void CompareSync()
    {
        if (latestSync.Count < 2)
        {
            return;
        }

        var players = latestSync.Keys.ToList();
        var (f1, h1) = latestSync[players[0]];
        var (f2, h2) = latestSync[players[1]];

        if (f1 != f2)
        {
            Console.WriteLine($"[校验] 帧号不同，跳过：{players[0]}={f1} {players[1]}={f2}");
            return;
        }

        bool same = h1 == h2;
        Console.WriteLine($"[校验] 帧 {f1}：{players[0]}=0x{h1:X8} {players[1]}=0x{h2:X8} → {(same ? "一致" : "不一致！不同步")}");
    }
}
