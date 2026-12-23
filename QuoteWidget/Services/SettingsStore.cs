using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuoteWidget.Models;

namespace QuoteWidget.Services;

public static class SettingsStore
{
    /// <summary>
    /// 数据目录：默认 %APPDATA%\QuoteWidget。可用启动参数 --data-dir=路径 或环境变量 SHIJU_DATA_DIR
    /// 重定向（便携多配置 / 自动化测量用）；路径不可用时回退默认目录。
    /// </summary>
    public static readonly string DataDir = ResolveDataDir();

    private static string ResolveDataDir()
    {
        const string prefix = "--data-dir=";
        try
        {
            string? custom = null;
            foreach (var arg in Environment.GetCommandLineArgs())
            {
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    custom = arg[prefix.Length..].Trim().Trim('"');
            }
            custom ??= Environment.GetEnvironmentVariable("SHIJU_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(custom))
            {
                custom = Path.GetFullPath(custom);
                Directory.CreateDirectory(custom);
                return custom;
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuoteWidget");
    }

    private static readonly string FilePath = Path.Combine(DataDir, "settings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppSettings Load()
    {
        AppSettings? loaded = null;
        try
        {
            if (File.Exists(FilePath))
                loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options);
        }
        catch (Exception ex)
        {
            // 配置损坏：记日志、留备份（不删原文件），回退默认值
            Log.Warn("settings.json 损坏，已回退默认设置：" + FilePath + "（" + ex.Message + "）");
            FavoritesStore.BackupCorruptFile(FilePath);
        }
        loaded ??= new AppSettings();

        // v2 配置默认半透明卡片，用户反馈边框突兀：v3 起默认全透明纯文字
        if (loaded.SettingsVersion < 3)
        {
            loaded.BgMode = BackgroundMode.Transparent;
            loaded.SettingsVersion = 3;
            Save(loaded);
        }
        return loaded;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            // 原子写（与 FavoritesStore/EncounterLog 一致）：先写临时文件再 File.Move 覆盖
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* 保存失败不打断运行，下次改动再试 */ }
    }
}
