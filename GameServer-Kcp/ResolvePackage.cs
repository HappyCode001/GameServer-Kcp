using System;
using System.Text;
using Google.Protobuf;

namespace GameServerKcp;

/// <summary>
/// ★ [恢复] mesType 分发（服务端侧）：
/// type0 收集 PlayerID，满 2 人 → 广播 PlayerList + new GamePlay；
/// type1 解析 HeroPosition → 按 Player 入队（55→p1q / 66→p2q）；
/// type2 ReplayRequest → FindKeyframe → FrameBatch；
/// type5 SyncCheck / type6 StateSnapshot → GamePlay 缓存；
/// type7 Ping 原样回 type 8（已停用，留给旧版本）。
/// </summary>
internal static class ResolvePackage
{
    public static void Resolve(ClientKcpSession session, byte[] data, KcpServer server)
    {
        int mesType = BitConverter.ToInt32(data, 0);
        switch (mesType)
        {
            case 0: // Hello：打日志 + 登记 PlayerID
                server.OnHello(session, Encoding.UTF8.GetString(data, 4, data.Length - 4));
                break;

            case 1: // HeroPosition（本帧输入）
                if (server.GamePlay == null)
                {
                    break;   // ★ 坑 12：无对局时丢弃输入帧
                }

                HeroPosition pos = HeroPosition.Parser.ParseFrom(data, 4, data.Length - 4);
                server.GamePlay.EnqueueInput(pos.Player, pos);
                break;

            case 2: // ReplayRequest：请求补帧
                if (server.GamePlay == null)
                {
                    break;
                }

                ReplayRequest req = ReplayRequest.Parser.ParseFrom(data, 4, data.Length - 4);
                FrameBatch? batch = server.GamePlay.FindKeyframe(req.FromFrame, session.Conv);
                if (batch != null)
                {
                    server.Send(session, KcpServer.Wrap(3, batch));
                }
                else
                {
                    Console.WriteLine($"[追帧] conv={session.Conv} 暂无可用关键帧（本地帧 {req.FromFrame}）");
                }
                break;

            case 5: // SyncCheck：缓存双方最新帧供 5 秒比对
                if (server.GamePlay == null)
                {
                    break;
                }

                SyncCheck sc = SyncCheck.Parser.ParseFrom(data, 4, data.Length - 4);
                server.GamePlay.RecordSync(session.Conv, sc.Frame, sc.Hash);
                break;

            case 6: // StateSnapshot：每 75 帧上传的关键帧，按玩家各存最近一份
                if (server.GamePlay == null)
                {
                    break;
                }

                StateSnapshot snap = StateSnapshot.Parser.ParseFrom(data, 4, data.Length - 4);
                server.GamePlay.OnStateSnapshot(session.Conv, snap);
                Console.WriteLine($"[快照] conv={session.Conv} 帧 {snap.Frame}（{snap.Heroes.Count} 英雄）");
                break;

            case 7: // Ping：原样回 type 8（已停用，留给旧版本）
                server.Send(session, data);
                break;

            default:
                break;
        }
    }
}
