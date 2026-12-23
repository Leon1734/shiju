using System.IO;
using System.Text;
using QuoteWidget.Models;
using QuoteWidget.Services;
using Xunit;

namespace QuoteWidget.Tests;

/// <summary>
/// 收藏编辑 / 备注相关测试。全部通过 new FavoritesStore(临时目录路径) 隔离，
/// 不构造默认 FavoritesStore、不触碰 AppServices，绝不读写 %APPDATA% 下的真实用户收藏文件。
/// </summary>
public class FavoritesStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _filePath;

    public FavoritesStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "QuoteWidgetTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _filePath = Path.Combine(_tempDir, "favorites.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    private FavoritesStore NewStore() => new(_filePath);

    // ———————— TagList.Parse ————————

    [Fact]
    public void 标签解析_空与空白返回空表()
    {
        Assert.Empty(TagList.Parse(null));
        Assert.Empty(TagList.Parse(""));
        Assert.Empty(TagList.Parse("   "));
        Assert.Empty(TagList.Parse(" , ， ； "));
    }

    [Fact]
    public void 标签解析_支持中英文逗号分号斜杠与空格()
    {
        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, TagList.Parse("a b,c；d/e"));
        Assert.Equal(new[] { "诗", "词" }, TagList.Parse("诗，词"));
        Assert.Equal(new[] { "诗", "词" }, TagList.Parse("诗;词"));
        Assert.Equal(new[] { "诗", "词" }, TagList.Parse("诗/词"));
    }

    [Fact]
    public void 标签解析_去重忽略大小写且保序()
    {
        Assert.Equal(new[] { "A", "诗" }, TagList.Parse("A a 诗 诗"));
        Assert.Equal(new[] { "b", "A" }, TagList.Parse("b A")); // 保序：保留首次出现的写法
    }

    // ———————— Update ————————

    [Fact]
    public void 更新_改名成功并触发Changed()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "旧句子", Source = "出处A", Category = "movie" });
        var item = store.Items[0];
        int fired = 0;
        store.Changed += () => fired++;

        Assert.True(store.Update(item, "新句子", "出处B", new[] { "诗", "海" }, "随手记"));
        Assert.Equal(1, fired);
        Assert.Equal("新句子", item.Text);
        Assert.Equal("出处B", item.Source);
        Assert.Equal(new List<string> { "诗", "海" }, item.Tags);
        Assert.Equal("随手记", item.Note);

        // 已落盘：用同一路径另开一个实例加载验证
        var reloaded = NewStore();
        reloaded.Load();
        Assert.Equal("新句子", reloaded.Items[0].Text);
        Assert.Equal("出处B", reloaded.Items[0].Source);
    }

    [Fact]
    public void 更新_正文首尾空白被去除_标签被规范化()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "原句" });
        var item = store.Items[0];

        Assert.True(store.Update(item, "  新句子  ", "", new[] { "a,b", " c ", "A" }, ""));
        Assert.Equal("新句子", item.Text);
        Assert.Equal(new List<string> { "a", "b", "c" }, item.Tags); // 拆分 + 去重（忽略大小写）
    }

    [Fact]
    public void 更新_改成与另一条相同文本返回false且原值不变()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "句子一" });
        store.Toggle(new Quote { Text = "句子二" }); // Insert(0) → Items[0] = 句子二
        var item = store.Items[0];
        var other = store.Items[1];

        Assert.False(store.Update(item, "句子一", "新出处", new[] { "标签" }, "备注"));
        Assert.Equal("句子二", item.Text);   // 原值不变
        Assert.Equal("", item.Source);
        Assert.Empty(item.Tags);
        Assert.Equal("", item.Note);
        Assert.Equal("句子一", other.Text);  // 另一条也没被影响

        // 改成与自身相同的正文不算重复 → 允许
        Assert.True(store.Update(item, "句子二", "", Array.Empty<string>(), ""));
    }

    [Fact]
    public void 更新_空白正文返回false()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "原句" });
        var item = store.Items[0];

        Assert.False(store.Update(item, "", "", Array.Empty<string>(), ""));
        Assert.False(store.Update(item, "   ", "x", new[] { "t" }, "n"));
        Assert.False(store.Update(item, null!, "x", new[] { "t" }, "n"));
        Assert.Equal("原句", item.Text); // 拒绝后保持原值
    }

    [Fact]
    public void 更新_备注与标签写入正确()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "句子" });
        var item = store.Items[0];

        Assert.True(store.Update(item, "句子", "出处", new[] { "海", "诗" }, "好句摘抄"));
        Assert.Equal("好句摘抄", item.Note);
        Assert.Equal("📝 好句摘抄", item.NoteDisplay); // 有备注
        Assert.Equal(new List<string> { "海", "诗" }, item.Tags);

        item.Note = "";
        Assert.Equal("", item.NoteDisplay); // 清空备注后显示文本为空
    }

    // ———————— Note 的 JSON 往返与旧格式兼容 ————————

    [Fact]
    public void 备注与正文_JSON往返一致()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "山有木兮木有枝", Source = "《越人歌》" });
        store.Update(store.Items[0], store.Items[0].Text, store.Items[0].Source,
                     new[] { "古诗" }, "心悦君兮君不知");

        var reloaded = NewStore();
        reloaded.Load();
        var item = Assert.Single(reloaded.Items);
        Assert.Equal("山有木兮木有枝", item.Text);
        Assert.Equal("心悦君兮君不知", item.Note);
        Assert.Equal(new List<string> { "古诗" }, item.Tags);
    }

    [Fact]
    public void 旧格式JSON无Note字段_加载后备注为空()
    {
        // 手写一份不含 Note 字段的旧格式 favorites.json
        File.WriteAllText(_filePath,
            """
            [
              {
                "Text": "旧收藏",
                "Source": "旧出处",
                "Category": "movie",
                "SavedAt": "2025-01-01T10:00:00",
                "Tags": [ "老标签" ]
              }
            ]
            """, Encoding.UTF8);

        var store = NewStore();
        store.Load();
        var item = Assert.Single(store.Items);
        Assert.Equal("旧收藏", item.Text);
        Assert.Equal("", item.Note);        // 反序列化后保持默认空字符串
        Assert.Equal("", item.NoteDisplay); // 列表据此隐藏备注行
        Assert.Equal("老标签", Assert.Single(item.Tags));
    }

    // ———————— 导出 ————————

    [Fact]
    public void 导出_有备注的条目在Markdown与TXT中都带备注()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "带备注的句子" });
        store.Update(store.Items[0], "带备注的句子", "某出处", new[] { "诗" }, "好句摘抄");
        store.Toggle(new Quote { Text = "无备注的句子" });

        string md = Path.Combine(_tempDir, "out.md");
        string txt = Path.Combine(_tempDir, "out.txt");
        store.Export(md, markdown: true);
        store.Export(txt, markdown: false);

        string mdText = File.ReadAllText(md);
        string txtText = File.ReadAllText(txt);

        Assert.Contains("备注：好句摘抄", mdText);
        Assert.Contains("备注：好句摘抄", txtText);

        // Markdown：备注紧跟在有备注条目的行末；无备注条目所在行不含“备注：”
        var mdNoteLine = Assert.Single(File.ReadAllLines(md), l => l.Contains("带备注的句子"));
        Assert.EndsWith("备注：好句摘抄", mdNoteLine);
        var mdNoNoteLine = Assert.Single(File.ReadAllLines(md), l => l.Contains("无备注的句子"));
        Assert.DoesNotContain("备注：", mdNoNoteLine);

        // TXT：备注另起一行；无备注条目段落不含“备注：”
        Assert.Contains("\n备注：好句摘抄", txtText);
        Assert.DoesNotContain("无备注的句子备注：", txtText);
    }

    [Fact]
    public void 导出_全部无备注时不出现备注字样()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "只有正文" });

        string md = Path.Combine(_tempDir, "a.md");
        string txt = Path.Combine(_tempDir, "a.txt");
        store.Export(md, markdown: true);
        store.Export(txt, markdown: false);

        Assert.DoesNotContain("备注：", File.ReadAllText(md));
        Assert.DoesNotContain("备注：", File.ReadAllText(txt));
    }

    // ———————— 损坏文件备份与原子写（W3） ————————

    [Fact]
    public void 损坏文件_加载当作空并生成损坏备份_原文件保留()
    {
        File.WriteAllText(_filePath, "{{{ 这不是合法 JSON");

        var store = NewStore();
        store.Load(); // 不抛异常

        Assert.Empty(store.Items); // 损坏 → 当作空收藏夹
        var backup = Assert.Single(Directory.GetFiles(_tempDir, "favorites.损坏备份-*.json"));
        Assert.Equal("{{{ 这不是合法 JSON", File.ReadAllText(backup)); // 备份内容 = 损坏内容
        Assert.Equal("{{{ 这不是合法 JSON", File.ReadAllText(_filePath)); // 原文件不删
    }

    [Fact]
    public void 保存_原子替换_不残留临时文件且可再次加载()
    {
        var store = NewStore();
        store.Toggle(new Quote { Text = "原子写句子", Source = "出处" });

        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp")); // 临时文件已被原子替换掉
        var reloaded = NewStore();
        reloaded.Load();
        Assert.Equal("原子写句子", Assert.Single(reloaded.Items).Text);
        Assert.Equal("出处", Assert.Single(reloaded.Items).Source);
    }
}
