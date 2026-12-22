using QuoteWidget.Services;
using Xunit;

namespace QuoteWidget.Tests;

public class SpeechServiceTests
{
    // —— NormalizeForSpeech：把句子整理成适合朗读的文本 ——

    [Theory]
    [InlineData("第一行\n第二行", "第一行，第二行")]     // 换行 → 中文逗号
    [InlineData("第一行\r\n第二行", "第一行，第二行")]    // Windows 换行
    [InlineData("你好   世界", "你好 世界")]              // 多个空格合并为一个
    [InlineData("a\t\tb\nc", "a b，c")]                  // 制表符也算空白
    [InlineData("  前后有空格  ", "前后有空格")]           // 去首尾空白
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void 朗读文本整理(string? text, string expected)
    {
        Assert.Equal(expected, SpeechService.NormalizeForSpeech(text));
    }

    [Fact]
    public void 超长文本截断到1500字()
    {
        Assert.Equal(1500, SpeechService.NormalizeForSpeech(new string('a', 1600)).Length);
        Assert.Equal(1500, SpeechService.NormalizeForSpeech(new string('好', 1500)).Length);
    }

    // —— IsCjkDominant：中日韩文字占字母类字符 30% 及以上 → true ——

    [Theory]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("你好世界", true)]
    [InlineData("Hello world", false)]
    [InlineData("Hello 你好", false)]          // 2/7 ≈ 28.6% < 30%
    [InlineData("敏捷的棕色狐狸 jumps", true)]  // 7/12 ≈ 58.3% ≥ 30%
    [InlineData("こんにちは世界", true)]        // 假名也算中日韩
    [InlineData("1234 你好", true)]            // 数字不算字母类字符，只按字母算 2/2
    public void 中日韩占比判定(string? text, bool expected)
    {
        Assert.Equal(expected, SpeechService.IsCjkDominant(text));
    }

    // —— PickAutoVoiceId：按文本语言从语音列表选中文语音 ——

    private static readonly SpeechVoice EnUs = new("tts_en", "Microsoft Zira", "409", "Female");
    private static readonly SpeechVoice ZhCn = new("tts_cn", "Microsoft Huihui", "804", "Female");
    private static readonly SpeechVoice ZhTw = new("tts_tw", "Microsoft Yating", "404", "Female");

    [Fact]
    public void 有简中语音优先选简中()
    {
        var voices = new List<SpeechVoice> { EnUs, ZhCn, ZhTw };
        Assert.Equal("tts_cn", SpeechService.PickAutoVoiceId("你好世界", voices));
    }

    [Fact]
    public void 只有繁中语音时选繁中()
    {
        var voices = new List<SpeechVoice> { EnUs, ZhTw };
        Assert.Equal("tts_tw", SpeechService.PickAutoVoiceId("敏捷的棕色狐狸", voices));
    }

    [Fact]
    public void 无中文语音返回空()
    {
        var voices = new List<SpeechVoice> { EnUs };
        Assert.Equal("", SpeechService.PickAutoVoiceId("你好世界", voices));
    }

    [Fact]
    public void 语音列表为空返回空()
    {
        Assert.Equal("", SpeechService.PickAutoVoiceId("你好世界", new List<SpeechVoice>()));
    }

    [Fact]
    public void 英文文本不自动选中文语音()
    {
        var voices = new List<SpeechVoice> { EnUs, ZhCn };
        Assert.Equal("", SpeechService.PickAutoVoiceId("Hello world", voices));
    }

    [Fact]
    public void 空文本不自动选中文语音()
    {
        var voices = new List<SpeechVoice> { ZhCn };
        Assert.Equal("", SpeechService.PickAutoVoiceId("", voices));
    }

    // —— 实例与 SAPI 环境（不调用 Speak，不发声） ——

    [Fact]
    public void 语音枚举不抛异常且与可用性一致()
    {
        List<SpeechVoice> voices = new();
        var ex = Record.Exception(() => voices = SpeechService.Instance.GetVoices());
        Assert.Null(ex);
        if (SpeechService.Instance.IsAvailable)
            Assert.True(voices.Count > 0);  // 可用却没有一个语音 → 不一致
        else
            Assert.Empty(voices);
    }
}
