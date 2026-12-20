using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class NotificationPolicyTests
{
    [Fact]
    public void AppSettings_NotificationDefaults_AreEnabled()
    {
        var s = new AppSettings();
        Assert.True(s.EnableDesktopNotifications);
        Assert.True(s.EnableNotificationSound);
        Assert.False(s.NotifyOnlyWhenUnfocused);
    }

    [Theory]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, false, false, false, true)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, true, false, false, true)]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, true, true, true, true)]
    public void ShouldShowToast_EvaluatesPolicyCorrectly(
        bool enabled,
        bool onlyUnfocused,
        bool isForeground,
        bool forceTest,
        bool expected)
    {
        var settings = new AppSettings
        {
            EnableDesktopNotifications = enabled,
            NotifyOnlyWhenUnfocused = onlyUnfocused
        };
        Assert.Equal(expected, NotificationPolicyEvaluator.ShouldShowToast(settings, isForeground, forceTest));
    }

    [Theory]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, true, false, false, true)]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, true, true, true, true)]
    public void ShouldPlaySound_EvaluatesPolicyCorrectly(
        bool soundEnabled,
        bool onlyUnfocused,
        bool isForeground,
        bool forceTest,
        bool expected)
    {
        var settings = new AppSettings
        {
            EnableNotificationSound = soundEnabled,
            NotifyOnlyWhenUnfocused = onlyUnfocused
        };
        Assert.Equal(expected, NotificationPolicyEvaluator.ShouldPlaySound(settings, isForeground, forceTest));
    }

    [Fact]
    public void NormalizeToastText_CleansWhitespaceFallbackAndTruncates()
    {
        Assert.Equal("Fallback", NotificationPolicyEvaluator.NormalizeToastText("   ", "Fallback", 50));
        Assert.Equal("Hello World", NotificationPolicyEvaluator.NormalizeToastText("Hello\r\n  World", "Fallback", 50));
        Assert.Equal("ABCDEFG...", NotificationPolicyEvaluator.NormalizeToastText("ABCDEFGHIJKLMN", "Fallback", 10));
    }
}
