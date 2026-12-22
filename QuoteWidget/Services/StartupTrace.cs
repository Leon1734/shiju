using System.Diagnostics;

namespace QuoteWidget.Services;

/// <summary>
/// 启动耗时埋点：以进程启动时刻为起点，记录各阶段耗时到日志（"startup: 阶段 Nms"），
/// 供 tools/perf/measure.ps1 读取做轻量化前后对比。
/// </summary>
public static class StartupTrace
{
    private static readonly DateTime Start = ReadStart();

    private static DateTime ReadStart()
    {
        try { return Process.GetCurrentProcess().StartTime; }
        catch { return DateTime.Now; }
    }

    /// <summary>自进程启动至今的毫秒数。</summary>
    public static long ElapsedMs => (long)(DateTime.Now - Start).TotalMilliseconds;

    public static void Mark(string stage) => Log.Info($"startup: {stage} {ElapsedMs}ms");
}
