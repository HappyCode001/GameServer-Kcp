using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace GameServerKcp;

/// <summary>
/// ★ [恢复] 一局：15Hz 步进（输入队列「合并」不「限量」）、整局帧历史、
/// 每玩家最近关键帧、SyncCheck 缓存。
/// ★ [修复] 没有任何输入之前不推帧：避免开局先广播一长串空 Herolist（无玩家、无帧号），
/// 冷启动客户端追帧时会一直回放这段空帧，LastFrame 卡在 int.MinValue，角色永远不能动。
/// </summary>
internal sealed class GamePlay
{
    private const int MaxCarryFrames = 2;   // 空队列时沿用上一条「移动量」的上限帧数（原 8）

    /// <summary>玩家 → 输入队列（type 1 入队）</summary>
    private readonly Dictionary<int, ConcurrentQueue<HeroPosition>> inputQueues = new();

    /// <summary>玩家 → 累计收到的输入条数（状态行用）</summary>
    private readonly Dictionary<int, int> inputTotals = new();

    /// <summary>玩家 → 最近合并出的输入（队列为空时沿用）</summary>
    private readonly Dictionary<int, HeroPosition> lastInput = new();

    /// <summary>玩家 → 最近一次 SyncCheck（frame, hash）</summary>
    private readonly Dictionary<int, (int frame, int hash)> latestSync = new();

    /// <summary>整局帧历史：frameId → Herolist（保留整局，不截断，供追帧增量）</summary>
    private readonly SortedDictionary<int, Herolist> frameHistory = new();

    /// <summary>玩家 → 最近一次 StateSnapshot 关键帧</summary>
    private readonly Dictionary<int, StateSnapshot> snapshots = new();

    private int serverFrame;
    private int snapshotCount;
    private int syncOk;
    private int syncBad;

    public int ServerFrame => serverFrame;

    /// <summary>累计收到的关键帧数量（状态行用）。</summary>
    public int SnapshotCount => snapshotCount;

    public void EnqueueInput(int player, HeroPosition pos)
    {
        if (!inputQueues.TryGetValue(player, out var q))
        {
            q = new ConcurrentQueue<HeroPosition>();
            inputQueues[player] = q;
        }
        q.Enqueue(pos);
        inputTotals[player] = inputTotals.GetValueOrDefault(player) + 1;
    }

    public void OnStateSnapshot(int player, StateSnapshot snap)
    {
        snapshots[player] = snap;
        snapshotCount++;
    }

    public void RecordSync(int player, int frame, int hash)
        => latestSync[player] = (frame, hash);

    /// <summary>15Hz 步进：TakeLatest() 合并队列 → Herolist → 广播</summary>
    public void Update(KcpServer server)
    {
        // ★ [修复] 还没收到任何输入时不推帧：此时推出来的全是空 Herolist，
        // 客户端既没有玩家可应用、也没有帧号可推进，追帧会死循环在最早 100 帧上。
        if (inputQueues.Count == 0)
        {
            return;
        }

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
            bool attack = false, skill = false, skill2 = false, skill3 = false;
            while (q.TryDequeue(out var p))
            {
                latest = p;
                attack |= p.Attack;
                skill |= p.Skill;
                skill2 |= p.Skill2;
                skill3 |= p.Skill3;
            }

            if (latest != null)
            {
                latest.Attack = attack;
                latest.Skill = skill;
                latest.Skill2 = skill2;
                latest.Skill3 = skill3;
                latest.FrameID = serverFrame;
                latest.Player = player;
                lastInput[player] = latest;
                return latest;
            }
        }

        // 队列空：只沿用上一条的「移动量」（最多 MaxCarryFrames 帧，ClientMs=0 占位帧，客户端跳过不算子延迟）
        // ★ [修复] 2026-12-02：两个滑动根因都在这里
        //   1) Attack / Skill 是一次性事件，绝不能沿用：原来整条复制会在空队列时把出招连续重复最多 8 帧，
        //      攻击被反复触发（ATKCD 一归零就又打）、技能每帧执行一次 Skill_Over（每帧 +4 米）；
        //   2) 不能把 carry 写回 lastInput：写回等于每帧刷新 FrameID，`serverFrame - last.FrameID` 永远是 1，
        //      「最多 N 帧」形同虚设 —— 松手后移动量会被无限沿用，表现就是「角色自己一直往前滑」。
        if (lastInput.TryGetValue(player, out var last) && serverFrame - last.FrameID <= MaxCarryFrames)
        {
            return new HeroPosition
            {
                FrameID = serverFrame,
                Player = player,
                Vertical = last.Vertical,
                Horizental = last.Horizental,
                Rotation = last.Rotation,
                Attack = false,
                Skill = false,
                Skill2 = false,
                Skill3 = false,
                ClientMs = 0
            };
        }

        // 超过 8 帧无输入：零输入帧（英雄停），保证确定性
        var zero = new HeroPosition { FrameID = serverFrame, Player = player };
        lastInput[player] = zero;
        return zero;
    }

    /// <summary>
    /// ★ [恢复] 追帧：优先取「对端」最新关键帧（须 frame > fromFrame 且 Heroes.Count >= 2），
    /// 之后 frameHistory 里 > 关键帧的增量按帧号升序装批（每批 ≤100 帧）。
    /// ★ [修复] 关键帧不存在时不能直接返回 null（2026-11-30 实测死锁）：
    /// 客户端 `InitHero` 会把 `LastFrame` 重置成 `int.MinValue` 并清场（英雄回出生点、物理体清空），
    /// 也就是「处于第 0 帧的初始状态」；而关键帧要客户端跑满 75 帧才会上传 —— 两个客户端都卡在等关键帧，
    /// 谁都不跑帧，谁都不发快照，于是永远收不到 FrameBatch，角色一步都动不了。
    /// 修法：没有关键帧时按「纯增量」回放 —— fromFrame &lt; 1 从第 1 帧开始（冷启动/重连的初始状态），
    /// 否则从 fromFrame+1 继续（客户端已按顺序应用到这里，状态自洽）。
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

        // 有快照 → 从快照往后；没快照 → 从「初始状态」(0) 或「本地已应用处」(fromFrame) 往后
        int baseFrame = ((key != null) ? key.Frame : ((fromFrame < 1) ? 0 : fromFrame));

        var batch = new FrameBatch
        {
            ServerFrame = serverFrame,
            FromFrame = baseFrame
        };
        if (key != null)
        {
            batch.Snapshot = key;
        }

        foreach (var (f, list) in frameHistory)
        {
            if (f <= baseFrame) continue;
            batch.Frames.Add(list);
            if (batch.Frames.Count >= 100) break;
        }

        if (batch.Snapshot == null && batch.Frames.Count == 0)
        {
            return null;
        }

        return batch;
    }

    /// <summary>
    /// ★ [恢复] 同步校验（每 5 秒）：比对双方最新 SyncCheck 帧——
    /// 帧号不同则跳过；否则比对 hash，只在「不一致」时告警（一致不刷屏，状态行里有计数）。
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
            syncBad++;
            Log.Tag(LogTag.Sync, $"校验跳过：帧号不同 {players[0]}={f1} {players[1]}={f2}");
            return;
        }

        if (h1 == h2)
        {
            syncOk++;
            return;
        }

        syncBad++;
        Log.Tag(LogTag.Sync, $"校验不一致：帧 {f1}，{players[0]}=0x{h1:X8} {players[1]}=0x{h2:X8}");
    }

    /// <summary>状态行：每个玩家累计输入条数。</summary>
    public string InputSummary()
    {
        if (inputTotals.Count == 0)
        {
            return "0";
        }

        var parts = new List<string>(inputTotals.Count);
        foreach (var kv in inputTotals.OrderBy(k => k.Key))
        {
            parts.Add($"{kv.Key}:{kv.Value}");
        }
        return string.Join(" ", parts);
    }

    /// <summary>状态行：同步校验结果统计。</summary>
    public string SyncSummary()
    {
        if (syncOk == 0 && syncBad == 0)
        {
            return "校验 -";
        }
        return $"校验 一致{syncOk}/异常{syncBad}";
    }
}
