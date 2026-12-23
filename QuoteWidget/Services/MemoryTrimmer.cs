using System.Runtime.InteropServices;

namespace QuoteWidget.Services;

/// <summary>
/// 空闲瘦身：把进程工作集里暂时不用的页交还系统。被交还的页仍在待机列表里，再次用到时只是软缺页
/// （不读盘、不丢数据），所以只降"任务管理器里的内存"，不改变真实提交量。
/// 仅在少数时机各调用一次：启动稳定后、挂件隐藏时、锁定时；不做周期任务（频繁调用适得其反）。
/// </summary>
public static class MemoryTrimmer
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimumWorkingSetSize, IntPtr maximumWorkingSetSize);

    /// <summary>执行一次工作集裁剪；失败静默。</summary>
    public static void Trim()
    {
        try
        {
            // -1 / -1 = "尽可能清空工作集"
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch
        {
        }
    }
}
