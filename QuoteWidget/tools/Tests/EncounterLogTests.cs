using System.IO;
using QuoteWidget.Models;
using QuoteWidget.Services;
using Xunit;

namespace QuoteWidget.Tests;

/// <summary>EncounterLog（遇见历史）单元测试：全部使用临时目录与注入路径，不触碰真实用户文件。</summary>
public class EncounterLogTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public EncounterLogTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "QuoteWidgetTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "encounters.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    /// <summary>便捷记录：固定分类，显式时间便于断言顺序。</summary>
    private static void Record(EncounterLog log, string text, string source, DateTime at)
        => log.Record(text, source, "movie", at);

    // ———— 记录与顺序 ————

    [Fact]
    public void 记录与顺序_Recent按新到旧返回()
    {
        using var log = new EncounterLog(_path, 0);
        Record(log, "句子一", "出处一", new DateTime(2026, 9, 1, 10, 0, 0));
        Record(log, "句子二", "出处二", new DateTime(2026, 9, 2, 10, 0, 0));
        Record(log, "句子三", "出处三", new DateTime(2026, 9, 3, 10, 0, 0));

        Assert.Equal(3, log.Count);
        var recent = log.Recent(10);
        Assert.Equal(3, recent.Count);
        Assert.Equal("句子三", recent[0].Text);
        Assert.Equal("句子二", recent[1].Text);
        Assert.Equal("句子一", recent[2].Text);
    }

    [Fact]
    public void Recent_超出条数时只返回指定数量()
    {
        using var log = new EncounterLog(_path, 0);
        Record(log, "一", "s", new DateTime(2026, 9, 1, 8, 0, 0));
        Record(log, "二", "s", new DateTime(2026, 9, 1, 9, 0, 0));
        Record(log, "三", "s", new DateTime(2026, 9, 1, 10, 0, 0));

        var two = log.Recent(2);
        Assert.Equal(2, two.Count);
        Assert.Equal("三", two[0].Text);
        Assert.Equal("二", two[1].Text);
    }

    [Fact]
    public void 空白文本_忽略不记录()
    {
        using var log = new EncounterLog(_path, 0);
        log.Record("   ", "出处", "movie", new DateTime(2026, 9, 1, 8, 0, 0));
        log.Record("", "出处", "movie", new DateTime(2026, 9, 1, 8, 0, 0));
        Assert.Equal(0, log.Count);
    }

    // ———— 相邻去重 ————

    [Fact]
    public void 相邻去重_ABA共三条_AA只刷新时间()
    {
        using var log = new EncounterLog(_path, 0);
        var t1 = new DateTime(2026, 9, 1, 8, 0, 0);
        var t2 = new DateTime(2026, 9, 1, 9, 0, 0);
        var t3 = new DateTime(2026, 9, 1, 10, 0, 0);

        // A、B、A：A 不是最新一条时正常新增 → 共 3 条
        Record(log, "甲", "出处A", t1);
        Record(log, "乙", "出处B", t2);
        Record(log, "甲", "出处C", t3);
        Assert.Equal(3, log.Count);

        // A、A：最新一条与本次相同 → 不新增，只把 At 更新
        Record(log, "甲", "出处C", t2);
        Assert.Equal(3, log.Count);
        Assert.Equal(t2, log.Recent(10)[0].At);
    }

    // ———— 环形上限 ————

    [Fact]
    public void 上限_超出时丢弃最旧的()
    {
        using var log = new EncounterLog(_path, maxEntries: 3);
        for (int i = 1; i <= 5; i++)
            Record(log, $"句子{i}", "出处", new DateTime(2026, 9, 1, i, 0, 0));

        Assert.Equal(3, log.Count);
        var recent = log.Recent(10);
        Assert.Equal("句子5", recent[0].Text);
        Assert.Equal("句子4", recent[1].Text);
        Assert.Equal("句子3", recent[2].Text);
    }

    // ———— 搜索 ————

    [Fact]
    public void 搜索_句子与出处命中且大小写不敏感()
    {
        using var log = new EncounterLog(_path, 0);
        Record(log, "To be or not to be", "Hamlet", new DateTime(2026, 9, 1, 8, 0, 0));
        Record(log, "人生若只如初见", "纳兰性德", new DateTime(2026, 9, 1, 9, 0, 0));

        Assert.Single(log.Search("初见"));     // 按句子命中
        Assert.Single(log.Search("HAMLET"));   // 按出处命中，英文大小写不敏感
        Assert.Single(log.Search("to BE"));    // 句子英文大小写不敏感
        Assert.Empty(log.Search("   "));       // 空白关键词 → 空列表
        Assert.Empty(log.Search("不存在的句子"));
    }

    // ———— 持久化 ————

    [Fact]
    public void 持久化_Flush后新实例读到相同数据()
    {
        var t = new DateTime(2026, 9, 1, 8, 0, 0);
        using (var log = new EncounterLog(_path, 0))
        {
            Record(log, "句子一", "出处一", t);
            Record(log, "句子二", "出处二", t.AddHours(1));
            log.Flush();
        }

        using var again = new EncounterLog(_path, 0);
        Assert.Equal(2, again.Count);
        var recent = again.Recent(10);
        Assert.Equal("句子二", recent[0].Text);
        Assert.Equal(t.AddHours(1), recent[0].At);
        Assert.Equal("出处一", recent[1].Source);
    }

    [Fact]
    public void 防抖落盘_不Flush约2秒后也自动写出()
    {
        using (var log = new EncounterLog(_path, 0))
        {
            Record(log, "防抖句子", "出处", new DateTime(2026, 9, 1, 8, 0, 0));
            // 不调用 Flush：等 2 秒防抖计时器自动落盘
            Thread.Sleep(3000);
            // Dispose 会 Flush 补写，必须先断言文件已存在，才能真正验证计时器写盘
            Assert.True(File.Exists(_path), "防抖计时器应在约 2 秒后自动落盘");
        }

        using var again = new EncounterLog(_path, 0);
        Assert.Equal(1, again.Count);
        Assert.Equal("防抖句子", again.Recent(10)[0].Text);
    }

    // ———— 删除与清空 ————

    [Fact]
    public void 删除_按文本与时间都相同才匹配()
    {
        using var log = new EncounterLog(_path, 0);
        var t1 = new DateTime(2026, 9, 1, 8, 0, 0);
        var t2 = t1.AddHours(1);
        Record(log, "句子一", "出处一", t1);
        Record(log, "句子二", "出处二", t2);

        // 文本相同但时间不同 → 不命中
        Assert.False(log.Remove(new EncounterEntry { Text = "句子一", At = t2 }));
        Assert.Equal(2, log.Count);

        // 文本与时间都相同 → 删除成功
        Assert.True(log.Remove(new EncounterEntry { Text = "句子一", At = t1, Source = "出处一" }));
        Assert.Equal(1, log.Count);
        Assert.Equal("句子二", log.Recent(10)[0].Text);
    }

    [Fact]
    public void 清空_返回清掉的条数且可重复调用()
    {
        using var log = new EncounterLog(_path, 0);
        Record(log, "一", "s", new DateTime(2026, 9, 1, 8, 0, 0));
        Record(log, "二", "s", new DateTime(2026, 9, 1, 9, 0, 0));

        Assert.Equal(2, log.Clear());
        Assert.Equal(0, log.Count);
        Assert.Equal(0, log.Clear()); // 再清一次：0 条
        Assert.Empty(log.Recent(10));
    }

    // ———— 损坏文件 ————

    [Fact]
    public void 损坏文件_不抛异常且当作空()
    {
        File.WriteAllText(_path, "{{{ 这不是合法 JSON");
        using var log = new EncounterLog(_path, 0);

        Assert.Equal(0, log.Count);
        Assert.Empty(log.Recent(10));
        Assert.Empty(log.Search("任意"));
    }
}
