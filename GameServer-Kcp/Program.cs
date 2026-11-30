using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace GameServerKcp;

internal static class Program
{
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint WinTimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint WinTimeEndPeriod(uint period);

    /// <summary>
    /// ★ [恢复] Windows 计时器粒度 15.625ms：timeBeginPeriod(1) 后 Task/Thread 延时才准
    /// （实测 Task.Delay(10)≈15.5ms → 2.4ms）。服务端轮询 2ms 依赖这个。
    /// </summary>
    internal static class TimerResolution
    {
        public static void Enable(uint ms)
        {
            if (OperatingSystem.IsWindows())
            {
                try { WinTimeBeginPeriod(ms); } catch { }
            }
        }

        public static void Disable()
        {
            if (OperatingSystem.IsWindows())
            {
                try { WinTimeEndPeriod(1u); } catch { }
            }
        }
    }

    private static void Main(string[] args)
    {
        TimerResolution.Enable(1);

        using var server = new KcpServer();
        server.Start(9000);
        Console.WriteLine("[服务端] KCP 监听 UDP 9000（按 Q 退出）");

        while (true)
        {
            try
            {
                if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Q) break;
            }
            catch (InvalidOperationException)
            {
                // 无控制台输入（重定向/后台运行）时不能查 KeyAvailable，退化成无限等待
                Thread.Sleep(1000);
                continue;
            }
            Thread.Sleep(50);
        }

        TimerResolution.Disable();
    }
}
