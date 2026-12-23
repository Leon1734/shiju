using QuoteWidget.Services;
using Xunit;

namespace QuoteWidget.Tests;

/// <summary>朗读安全阀按时长自适应：音频设备不可用时 SAPI 会一直报"朗读中"，短句不能等满 5 分钟。</summary>
public class SpeechSafetyValveTests
{
    [Theory]
    [InlineData("", 15)]                 // 下限 15 秒
    [InlineData("短句", 15)]              // 8 + 2×0.45 = 8.9 → 夹到 15
    public void 安全阀时长按时长自适应(string text, double expectedSeconds)
    {
        Assert.Equal(expectedSeconds, SpeechService.MaxDurationFor(text).TotalSeconds, precision: 3);
    }

    [Fact]
    public void 安全阀每字递增()
    {
        // 8 + 40×0.45 = 26 秒；8 + 200×0.45 = 98 秒
        Assert.Equal(26, SpeechService.MaxDurationFor(new string('字', 40)).TotalSeconds, precision: 3);
        Assert.Equal(98, SpeechService.MaxDurationFor(new string('字', 200)).TotalSeconds, precision: 3);
    }

    [Fact]
    public void 安全阀最长五分钟()
    {
        Assert.Equal(300, SpeechService.MaxDurationFor(new string('字', 1500)).TotalSeconds, precision: 3);
        Assert.Equal(300, SpeechService.MaxDurationFor(new string('字', 5000)).TotalSeconds, precision: 3);
    }

    [Fact]
    public void 安全阀对null文本取下限()
    {
        Assert.Equal(15, SpeechService.MaxDurationFor(null).TotalSeconds, precision: 3);
    }
}
