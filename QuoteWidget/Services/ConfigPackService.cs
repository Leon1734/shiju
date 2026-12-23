using System.IO;
using System.IO.Compression;
using System.Text;

namespace QuoteWidget.Services;

/// <summary>
/// 配置与内容打包：一键把「设置 + 收藏 + 词库 + 词典」导出为 zip（换电脑/分享），
/// 并可反向导入；也支持只导出词库包分享给朋友。
/// </summary>
public static class ConfigPackService
{
    public sealed record ImportSummary(int Settings, int Favorites, int Banks, int Dictionaries,
        int PicksMerged = 0, string? BackupDir = null);

    /// <summary>导出完整配置包。</summary>
    public static string ExportSettings(string targetZip)
    {
        SettingsStore.Save(AppServices.Settings); // 确保磁盘上是最新设置
        using var zip = ZipFile.Open(targetZip, ZipArchiveMode.Create);

        AddFile(zip, Path.Combine(SettingsStore.DataDir, "settings.json"), "settings.json");
        AddFile(zip, Path.Combine(SettingsStore.DataDir, "favorites.json"), "favorites.json");

        foreach (var file in EnumerateDir(QuoteRepository.BankDir, "*.md")
                     .Concat(EnumerateDir(QuoteRepository.BankDir, "*.txt")))
        {
            if (Path.GetFileName(file).StartsWith("README", StringComparison.OrdinalIgnoreCase)) continue;
            AddFile(zip, file, "词库/" + Path.GetFileName(file));
        }
        foreach (var file in EnumerateDir(OfflineDictEngine.DictDir, "*.txt"))
        {
            AddFile(zip, file, "词典/" + Path.GetFileName(file));
        }
        return targetZip;
    }

    /// <summary>
    /// 导入配置包：同名文件覆盖；导入前先把当前数据原样备份到 数据目录\导入备份-时间戳\（出问题可手动找回）。
    /// 例外：「我的拾句」是用户随手收集的私有内容，按"合并"处理（只补进本机没有的句子），不覆盖。
    /// </summary>
    public static ImportSummary ImportSettings(string zipPath)
    {
        int settings = 0, favorites = 0, banks = 0, dicts = 0, picks = 0;
        string? backupDir = BackupCurrentData();
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // 目录项
            var name = entry.FullName.Replace('/', Path.DirectorySeparatorChar);

            if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase))
            {
                entry.ExtractToFile(Path.Combine(SettingsStore.DataDir, "settings.json"), true);
                settings++;
            }
            else if (name.Equals("favorites.json", StringComparison.OrdinalIgnoreCase))
            {
                entry.ExtractToFile(Path.Combine(SettingsStore.DataDir, "favorites.json"), true);
                favorites++;
            }
            else if (name.StartsWith("词库" + Path.DirectorySeparatorChar))
            {
                Directory.CreateDirectory(QuoteRepository.BankDir);
                if (entry.Name.Equals(PickService.BankFileName, StringComparison.OrdinalIgnoreCase))
                {
                    picks += MergePicks(entry);
                    continue;
                }
                entry.ExtractToFile(Path.Combine(QuoteRepository.BankDir, entry.Name), true);
                banks++;
            }
            else if (name.StartsWith("词典" + Path.DirectorySeparatorChar))
            {
                Directory.CreateDirectory(OfflineDictEngine.DictDir);
                entry.ExtractToFile(Path.Combine(OfflineDictEngine.DictDir, entry.Name), true);
                dicts++;
            }
        }
        return new ImportSummary(settings, favorites, banks, dicts, picks, backupDir);
    }

    /// <summary>把包里的「我的拾句」合并进本机文件：只追加本机没有的句子，返回追加条数。</summary>
    private static int MergePicks(ZipArchiveEntry entry)
    {
        string temp = Path.Combine(Path.GetTempPath(), "shiju-picks-" + Guid.NewGuid().ToString("N") + ".md");
        try
        {
            entry.ExtractToFile(temp, true);
            int added = 0;
            foreach (var quote in QuoteRepository.ParseBankFile(temp, PickService.Category))
                if (PickService.Instance.Add(quote.Text, quote.Source, out _)) added++;
            return added;
        }
        catch (Exception ex)
        {
            Log.Warn("config: 合并「我的拾句」失败 :: " + ex.Message);
            return 0;
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    /// <summary>导入前备份当前数据（设置 / 收藏 / 词库）；失败则中止导入，绝不无备份地覆盖。</summary>
    private static string BackupCurrentData()
    {
        var dir = Path.Combine(SettingsStore.DataDir, "导入备份-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(dir);
        foreach (var name in new[] { "settings.json", "favorites.json" })
        {
            var source = Path.Combine(SettingsStore.DataDir, name);
            if (File.Exists(source)) File.Copy(source, Path.Combine(dir, name));
        }
        if (Directory.Exists(QuoteRepository.BankDir))
        {
            var bankTarget = Path.Combine(dir, "词库");
            Directory.CreateDirectory(bankTarget);
            foreach (var file in Directory.EnumerateFiles(QuoteRepository.BankDir))
                File.Copy(file, Path.Combine(bankTarget, Path.GetFileName(file)));
        }
        return dir;
    }

    /// <summary>只导出词库（分享给朋友用），附一份放置说明；「我的拾句」是私人内容，不随分享包导出。</summary>
    public static int ExportBankPack(string targetZip)
    {
        using var zip = ZipFile.Open(targetZip, ZipArchiveMode.Create);
        int count = 0;
        foreach (var file in EnumerateDir(QuoteRepository.BankDir, "*.md")
                     .Concat(EnumerateDir(QuoteRepository.BankDir, "*.txt")))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.StartsWith("README", StringComparison.OrdinalIgnoreCase)) continue;
            if (fileName.Equals(PickService.BankFileName, StringComparison.OrdinalIgnoreCase)) continue;
            AddFile(zip, file, fileName);
            count++;
        }

        var readme = zip.CreateEntry("使用说明.txt");
        using var writer = new StreamWriter(readme.Open(), new UTF8Encoding(false));
        writer.WriteLine("拾句 · 词库包");
        writer.WriteLine("================");
        writer.WriteLine();
        writer.WriteLine("把本压缩包里的 .md / .txt 文件放到 拾句 程序目录的「词库」文件夹里，");
        writer.WriteLine("然后在 设置 → 内容 里点「刷新词库」即可使用（也可以直接替换内置分类文件）。");
        writer.WriteLine();
        writer.WriteLine("格式：每行一句，—— 后为出处；行首缩进的行会并入上一句（适合英中对照）。");
        return count;
    }

    private static IEnumerable<string> EnumerateDir(string dir, string pattern)
    {
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(dir, pattern)) yield return f;
    }

    private static void AddFile(ZipArchive zip, string path, string entryName)
    {
        if (!File.Exists(path)) return;
        zip.CreateEntryFromFile(path, entryName, CompressionLevel.Optimal);
    }
}
