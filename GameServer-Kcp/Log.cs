using System;

namespace GameServerKcp;

/// <summary>
/// 统一控制台日志：时间戳 + 级别 + 正文。
/// 约定：事件（连接/握手/开局/断开）用 Event，低频状态用 Status，
/// 高频且重复的东西（追帧、快照、校验通过、10054）绝不逐条打印，由调用方做节流。
/// ★ [新增] 2026-12-01：流程状态改用 <see cref="Tag"/> —— 标记头按「状态」着色、正文保持灰，
/// 状态词表与客户端 Assets/Script/Core/LogTags.cs 一一对应（连接/握手/房间/开局/追帧/同步/帧/断线/配置/错误）。
/// </summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static void Info(string message) => Write("信息", ConsoleColor.Gray, message);

    public static void Event(string message) => Write("事件", ConsoleColor.Cyan, message);

    public static void Status(string message) => Write("状态", ConsoleColor.DarkGray, message);

    public static void Warn(string message) => Write("警告", ConsoleColor.Yellow, message);

    public static void Error(string message) => Write("错误", ConsoleColor.Red, message);

    /// <summary>
    /// 流程状态日志：时间戳灰 → [标记] 按状态着色 → 正文灰。
    /// </summary>
    public static void Tag(LogTag tag, string message)
    {
        (string text, ConsoleColor color) = Describe(tag);
        lock (Gate)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.Write(DateTime.Now.ToString("HH:mm:ss"));
            Console.Write(' ');
            Console.ForegroundColor = color;
            Console.Write('[');
            Console.Write(text);
            Console.Write("] ");
            Console.ForegroundColor = ConsoleColor.Gray;
            Console.WriteLine(message);
            Console.ResetColor();
        }
    }

    /// <summary>状态 → (标记文字, 控制台颜色)；16 色映射，客户端用的是同一套色系。</summary>
    private static (string text, ConsoleColor color) Describe(LogTag tag) => tag switch
    {
        LogTag.Connect => ("连接", ConsoleColor.Cyan),
        LogTag.Hello => ("握手", ConsoleColor.Green),
        LogTag.Room => ("房间", ConsoleColor.Blue),
        LogTag.Start => ("开局", ConsoleColor.Magenta),
        LogTag.Replay => ("追帧", ConsoleColor.Yellow),
        LogTag.Sync => ("同步", ConsoleColor.DarkMagenta),
        LogTag.Frame => ("帧", ConsoleColor.Gray),
        LogTag.Drop => ("断线", ConsoleColor.DarkYellow),
        LogTag.Config => ("配置", ConsoleColor.DarkGray),
        LogTag.Error => ("错误", ConsoleColor.Red),
        _ => ("信息", ConsoleColor.White),
    };

    private static void Write(string level, ConsoleColor color, string message)
    {
        lock (Gate)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.Write(DateTime.Now.ToString("HH:mm:ss"));
            Console.Write(' ');
            Console.ForegroundColor = color;
            Console.Write('[');
            Console.Write(level);
            Console.Write("] ");
            Console.ForegroundColor = ConsoleColor.Gray;
            Console.WriteLine(message);
            Console.ResetColor();
        }
    }
}

/// <summary>流程状态标记（两端统一，见客户端 LogTags.cs）。</summary>
internal enum LogTag
{
    Info,
    Connect,
    Hello,
    Room,
    Start,
    Replay,
    Sync,
    Frame,
    Drop,
    Config,
    Error,
}
