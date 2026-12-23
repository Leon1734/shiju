using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace QuoteWidget.Tests;

/// <summary>
/// 测试环境初始化：把数据目录（SettingsStore.DataDir 及其派生的 Log 日志目录）重定向到
/// 本次测试运行专用的临时目录，保证测试绝不读写 %APPDATA%\QuoteWidget 下的真实用户文件。
/// ModuleInitializer 在测试程序集加载时执行，早于 QuoteWidget.dll 任何类型的静态初始化。
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        var dir = Path.Combine(Path.GetTempPath(), "QuoteWidgetTests_Data_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            Environment.SetEnvironmentVariable("SHIJU_DATA_DIR", dir);
            // 测试进程退出时尽力清理（失败静默，不影响结果）
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            };
        }
        catch
        {
            // 重定向失败：保持默认目录（所有数据类测试仍各自用注入的临时路径，不受影响）
        }
    }
}
