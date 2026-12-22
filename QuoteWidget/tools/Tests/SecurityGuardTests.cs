using QuoteWidget.Models;
using Xunit;

namespace QuoteWidget.Tests;

/// <summary>
/// 密钥红线守卫：仓库源码里智谱 Key 的默认值必须是占位符，真实 Key 只允许打包时注入。
/// 背景：v2.4.2 时打包注入后未还原，真实 Key 随提交进入公开仓库。
/// </summary>
public class SecurityGuardTests
{
    private const string Placeholder = "在这里填入你的智谱APIKey";

    [Fact]
    public void 源码默认Key必须是占位符()
    {
        Assert.Equal(Placeholder, new AppSettings().ZhipuApiKey);
        Assert.Equal(Placeholder, AppSettings.ZhipuKeyPlaceholder);
    }

    [Fact]
    public void 恢复默认不清空用户Key()
    {
        var settings = new AppSettings { ZhipuApiKey = "user-own-key" };
        settings.ResetToDefaults();
        Assert.Equal("user-own-key", settings.ZhipuApiKey);
    }
}
