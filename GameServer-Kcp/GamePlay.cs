using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace GameServerKcp;

/// <summary>
/// 一局：15Hz 步进（输入队列合并而非限量）、整局帧历史、每玩家最近关键帧、SyncCheck 缓存。
/// 收到任何输入前不推帧，否则冷启动客户端追帧会卡在空帧上。
/// </summary>
internal sealed class GamePlay
{
    private const int MaxCarryFrames = 2;   // 空队列时沿用上一条移动量的上限帧数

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

    /// <summary>15Hz 步进：TakeLatest 合并队列 → Herolist → 广播</summary>
    public void Update(KcpServer server)
    {
        // 没有任何输入前不推帧：空 Herolist 会让客户端追帧死循环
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
    /// 合并一帧输入：队列一次取空，移动量取最新、Attack/Skill 按位或；队列空时沿用上一条移动量。
    /// 只改写 FrameID，其余字段原样透传。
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

        // 队列空只沿用移动量：Attack/Skill 是一次性事件不能沿用；carry 也不能写回 lastInput，
        // 否则「最多 N 帧」失效，松手后角色会自己一直往前滑。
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

        // 超过上限无输入：零输入帧（英雄停），保证确定性
        var zero = new HeroPosition { FrameID = serverFrame, Player = player };
        lastInput[player] = zero;
        return zero;
    }

    /// <summary>
    /// 追帧：优先取对端最新关键帧（frame > fromFrame 且至少两个英雄），再按帧号升序装增量（每批 ≤100 帧）。
    /// 没有关键帧时按纯增量回放（fromFrame &lt; 1 从第 1 帧起），不能返回 null——否则两端互相等关键帧会死锁。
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

    /// <summary>同步校验（每 5 秒）：帧号不同则跳过，只在 hash 不一致时告警</summary>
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
