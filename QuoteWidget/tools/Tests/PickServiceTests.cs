using System.IO;
using QuoteWidget.Services;
using Xunit;

namespace QuoteWidget.Tests;

/// <summary>「拾取」服务测试：全部用临时目录里的独立文件，绝不碰真实词库与用户数据。</summary>
public class PickServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _filePath;
    private readonly PickService _service;

    public PickServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "QuoteWidgetTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _filePath = Path.Combine(_tempDir, "我的拾句.md");
        _service = new PickService(_filePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    // ———————— NormalizeText ————————

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n \n")]
    public void 规范化_无有效文本返回null(string? raw)
    {
        Assert.Null(PickService.NormalizeText(raw));
    }

    [Fact]
    public void 规范化_去掉行首引用符号()
    {
        Assert.Equal("春有百花秋有月", PickService.NormalizeText("> 春有百花秋有月"));
        Assert.Equal("夏有凉风冬有雪", PickService.NormalizeText("- 夏有凉风冬有雪"));
        Assert.Equal("捧着一颗心来", PickService.NormalizeText("* 捧着一颗心来"));
        Assert.Equal("不带半根草去", PickService.NormalizeText("| 不带半根草去"));
    }

    [Fact]
    public void 规范化_去掉整段成对引号()
    {
        Assert.Equal("知足常乐", PickService.NormalizeText("“知足常乐”"));
        Assert.Equal("知足常乐", PickService.NormalizeText("「知足常乐」"));
        Assert.Equal("Stay hungry", PickService.NormalizeText("\"Stay hungry\""));
        Assert.Equal("Stay foolish", PickService.NormalizeText("'Stay foolish'"));
        Assert.Equal("一以贯之", PickService.NormalizeText("“「一以贯之」”")); // 多层引号逐层剥
        // 不成对的引号保留原样
        Assert.Equal("他说“知足常乐”就好了", PickService.NormalizeText("他说“知足常乐”就好了"));
    }

    [Fact]
    public void 规范化_超过3行合并为一行()
    {
        Assert.Equal("一 二 三 四 五", PickService.NormalizeText("一\n二\n三\n四\n五"));
    }

    [Fact]
    public void 规范化_3行以内保留换行并去掉空行()
    {
        Assert.Equal("上句\n下句", PickService.NormalizeText("  上句  \n\n下句\n"));
    }

    [Fact]
    public void 规范化_超过300字截断加省略号()
    {
        var result = PickService.NormalizeText(new string('汉', 301));
        Assert.NotNull(result);
        Assert.Equal(new string('汉', 300) + "…", result);
        Assert.Equal(301, result.Length);
    }

    [Fact]
    public void 规范化_行内连续空白合并为一个空格()
    {
        Assert.Equal("道 可道 非常道", PickService.NormalizeText("道  可道\t  非常道"));
    }

    // ———————— SourceFromWindowTitle ————————

    [Theory]
    [InlineData("如何学习 - 知乎 - Google Chrome", "知乎")]
    [InlineData("notes.txt - 记事本", "notes.txt")]
    [InlineData("某个标题 - Visual Studio", "某个标题")]
    [InlineData("没有分隔符的标题", "没有分隔符的标题")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("报告 - Word", "报告")]
    [InlineData("资料 - Adobe Acrobat - Microsoft Edge", "资料")]
    public void 出处_从窗口标题提取(string? title, string expected)
    {
        Assert.Equal(expected, PickService.SourceFromWindowTitle(title));
    }

    [Fact]
    public void 出处_去掉零宽字符()
    {
        Assert.Equal("知乎", PickService.SourceFromWindowTitle("如\u200B何学习 - 知\u200B乎 - Google Chrome"));
    }

    [Fact]
    public void 出处_超长截断加省略号()
    {
        var expected = new string('长', 40) + "…";
        Assert.Equal(expected, PickService.SourceFromWindowTitle(new string('长', 50) + " - 记事本"));
    }

    // ———————— SplitSource ————————

    [Fact]
    public void 拆出处_带出处时拆开()
    {
        var (text, source) = PickService.SplitSource("静坐常思己过——曾国藩");
        Assert.Equal("静坐常思己过", text);
        Assert.Equal("曾国藩", source);
    }

    [Fact]
    public void 拆出处_没有出处时原样返回()
    {
        var (text, source) = PickService.SplitSource("没有出处的句子");
        Assert.Equal("没有出处的句子", text);
        Assert.Equal("", source);
    }

    [Fact]
    public void 拆出处_取最后一个破折号之后()
    {
        var (text, source) = PickService.SplitSource("前言——正文——出处");
        Assert.Equal("前言——正文", text);
        Assert.Equal("出处", source);
    }

    // ———————— 文件往返（写入 → ParseBankFile 读回） ————————

    [Fact]
    public void 文件往返_单行与两行句带出处()
    {
        Assert.True(_service.Add("知足常乐", "老子", out _));
        Assert.True(_service.Add("第一行\n第二行", "《译文》", out _));

        // 文件首行为标题（解析时被忽略）
        Assert.StartsWith("#", File.ReadLines(_filePath).First());

        var parsed = QuoteRepository.ParseBankFile(_filePath, "custom:我的拾句");
        Assert.Equal(2, parsed.Count);
        Assert.Equal("知足常乐", parsed[0].Text);
        Assert.Equal("老子", parsed[0].Source);
        Assert.Equal("第一行\n第二行", parsed[1].Text); // 两行句写为缩进续行，读回含换行
        Assert.Equal("《译文》", parsed[1].Source);
    }

    [Fact]
    public void 加载_文件不存在返回空列表()
    {
        Assert.Empty(_service.Load());
    }

    // ———————— 去重 / 更新 / 删除 ————————

    [Fact]
    public void 拾取_重复添加返回false且数量不变()
    {
        Assert.True(_service.Add("句A", "出处1", out _));
        Assert.True(_service.Contains("句A"));
        Assert.False(_service.Contains("句B"));

        Assert.False(_service.Add("句A", "出处2", out var error));
        Assert.Equal("这句已经在「我的拾句」里了", error);
        Assert.Single(_service.Load());

        Assert.False(_service.Add("   ", "", out var blankError)); // 空白文本
        Assert.Equal("句子不能为空", blankError);
    }

    [Fact]
    public void 更新_改名成功()
    {
        _service.Add("句A", "", out _);
        _service.Add("句B", "", out _);

        Assert.True(_service.Update("句A", "句C", "出处C", out _));
        var loaded = _service.Load();
        Assert.Equal(2, loaded.Count);
        Assert.Contains(loaded, q => q.Text == "句C" && q.Source == "出处C");
        Assert.DoesNotContain(loaded, q => q.Text == "句A");
    }

    [Fact]
    public void 更新_改成已存在的文本失败且内容不变()
    {
        _service.Add("句A", "源A", out _);
        _service.Add("句B", "源B", out _);

        Assert.False(_service.Update("句A", "句B", "新源", out var error));
        Assert.False(string.IsNullOrEmpty(error));
        var loaded = _service.Load();
        Assert.Equal(2, loaded.Count);
        Assert.Contains(loaded, q => q.Text == "句A" && q.Source == "源A");
        Assert.Contains(loaded, q => q.Text == "句B" && q.Source == "源B");
    }

    [Fact]
    public void 更新_找不到原句或改空失败()
    {
        Assert.False(_service.Update("不存在的句子", "新句", "", out var missError));
        Assert.False(string.IsNullOrEmpty(missError));

        _service.Add("句A", "", out _);
        Assert.False(_service.Update("句A", "   ", "", out var blankError));
        Assert.Equal("句子不能为空", blankError);
    }

    [Fact]
    public void 删除_成功后少一条()
    {
        _service.Add("句A", "", out _);
        _service.Add("句B", "", out _);

        Assert.True(_service.Remove("句A", out _));
        var loaded = _service.Load();
        Assert.Single(loaded);
        Assert.Equal("句B", loaded[0].Text);

        Assert.False(_service.Remove("句A", out var error)); // 再删一次失败
        Assert.False(string.IsNullOrEmpty(error));
    }

    // ———————— 入口校验（S1/W1）：写入内容必须能被 ParseBankFile 原样读回 ————————

    [Fact]
    public void 校验_A_整段只有出处_拒绝且不写文件()
    {
        Assert.False(_service.Add("——鲁迅", "", out var error));
        Assert.Equal("内容只有出处，没有句子正文", error);
        Assert.False(File.Exists(_filePath)); // 拒绝时不建文件
        Assert.Empty(_service.Load());

        Assert.False(_service.Add("——", "", out var dashError)); // 只有破折号本身同样拒绝
        Assert.Equal("内容只有出处，没有句子正文", dashError);
        Assert.False(File.Exists(_filePath));
    }

    [Fact]
    public void 校验_B_句中间含破折号_拒绝且文件保持原样()
    {
        Assert.True(_service.Add("已有的一句", "旧出处", out _));

        Assert.False(_service.Add("前段——中段\n后段", "", out var error));
        Assert.Equal("句子中间的“——”会被当作出处分隔符，请删掉它或改用单个“—”", error);

        var q = Assert.Single(_service.Load());
        Assert.Equal("已有的一句", q.Text); // 原文件一个字都没动
        Assert.Equal("旧出处", q.Source);
    }

    [Theory]
    [InlineData("2. 第二行")]
    [InlineData("2、第二行")]
    [InlineData("2．第二行")]
    public void 校验_C_续行以数字编号开头_拒绝且文件保持原样(string secondLine)
    {
        Assert.True(_service.Add("已有的一句", "", out _));

        Assert.False(_service.Add($"第一行\n{secondLine}", "", out var error));
        Assert.Equal("多行内容的续行不能以“数字.”开头（会被当作新句），请删掉行首编号", error);

        Assert.Single(_service.Load()); // 原文件保持原样
    }

    [Fact]
    public void 校验_D_文本含空行_空行被删除读回仍是一句()
    {
        Assert.True(_service.Add("上句\n\n下句", "", out _));
        var parsed = QuoteRepository.ParseBankFile(_filePath, PickService.Category);
        var q = Assert.Single(parsed); // 空行去掉：没有被拆成两条
        Assert.Equal("上句\n下句", q.Text);
    }

    [Fact]
    public void 校验_每行首尾空白被规整()
    {
        Assert.True(_service.Add("  第一行  \n\n   第二行   \n", "", out _));
        var parsed = QuoteRepository.ParseBankFile(_filePath, PickService.Category);
        var q = Assert.Single(parsed);
        Assert.Equal("第一行\n第二行", q.Text);
    }

    [Fact]
    public void 更新_改成只有出处_拒绝且原句不变()
    {
        _service.Add("旧句", "", out _);
        Assert.False(_service.Update("旧句", "——只有出处", "", out var error));
        Assert.Equal("内容只有出处，没有句子正文", error);
        Assert.Equal("旧句", Assert.Single(_service.Load()).Text);
    }

    // ———————— 往返（Add 规整 → ParseBankFile 读回一致） ————————

    [Fact]
    public void 往返_多行句续行以井号开头_写读一致()
    {
        Assert.True(_service.Add("正文开始\n# 这是缩进注释\n结尾", "", out _));
        var parsed = QuoteRepository.ParseBankFile(_filePath, PickService.Category);
        var q = Assert.Single(parsed);
        Assert.Equal("正文开始\n# 这是缩进注释\n结尾", q.Text); // 续行以 # 开头不再被当作标题丢弃
        Assert.Equal("", q.Source);
    }

    [Fact]
    public void 往返_多行句续行以三横线开头_写读一致()
    {
        Assert.True(_service.Add("正文开始\n--- 这是续行内容", "", out _));
        var parsed = QuoteRepository.ParseBankFile(_filePath, PickService.Category);
        var q = Assert.Single(parsed);
        Assert.Equal("正文开始\n--- 这是续行内容", q.Text);
    }

    [Fact]
    public void 往返_出处为空且句内自带破折号出处_Add层拆出()
    {
        Assert.True(_service.Add("知足常乐——老子", "", out _));
        var parsed = QuoteRepository.ParseBankFile(_filePath, PickService.Category);
        var q = Assert.Single(parsed);
        Assert.Equal("知足常乐", q.Text);
        Assert.Equal("老子", q.Source);
    }

    [Fact]
    public void 往返_句内多个破折号_取最后一个拆出处()
    {
        Assert.True(_service.Add("生活如此艰辛？——总是如此。——《这个杀手不太冷》", "", out _));
        var parsed = QuoteRepository.ParseBankFile(_filePath, PickService.Category);
        var q = Assert.Single(parsed);
        Assert.Equal("生活如此艰辛？——总是如此。", q.Text);
        Assert.Equal("《这个杀手不太冷》", q.Source);
    }

    [Fact]
    public void 往返_末行只有破折号出处_正文保留出处拆出()
    {
        Assert.True(_service.Add("正文\n——尾行出处", "", out _));
        var parsed = QuoteRepository.ParseBankFile(_filePath, PickService.Category);
        var q = Assert.Single(parsed);
        Assert.Equal("正文", q.Text);
        Assert.Equal("尾行出处", q.Source);
    }

    // ———————— Changed 事件 ————————

    [Fact]
    public void 拾取_增删改各触发Changed一次()
    {
        int fired = 0;
        _service.Changed += () => fired++;

        Assert.True(_service.Add("句A", "", out _));
        Assert.Equal(1, fired);

        Assert.False(_service.Add("句A", "", out _)); // 重复添加不触发
        Assert.Equal(1, fired);

        Assert.True(_service.Update("句A", "句B", "", out _));
        Assert.Equal(2, fired);

        Assert.True(_service.Remove("句B", out _));
        Assert.Equal(3, fired);
    }
}
