using Glacier.Core.Settings;

namespace Glacier.Core.Tests;

public sealed class ThemePreferenceTests
{
    [Fact]
    public void DefaultsToSystem() => Assert.Equal(ThemeMode.System, new ThemePreference().Mode);

    [Theory]
    [InlineData(ThemeMode.Light)]
    [InlineData(ThemeMode.Dark)]
    public void ExplicitThemeNotifiesAfterUpdatingState(ThemeMode mode)
    {
        var preference = new ThemePreference();
        var notifications = 0;
        preference.Changed += (sender, actual) =>
        {
            Assert.Same(preference, sender);
            Assert.Equal(mode, actual);
            Assert.Equal(mode, preference.Mode);
            notifications++;
        };
        preference.Set(mode);
        preference.Set(mode);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void CanReturnToSystemFollowingAnExplicitTheme()
    {
        var preference = new ThemePreference();
        preference.Set(ThemeMode.Dark);
        preference.Set(ThemeMode.System);
        Assert.Equal(ThemeMode.System, preference.Mode);
    }

    [Fact]
    public void InvalidPreferenceDoesNotChangeState()
    {
        var preference = new ThemePreference();
        Assert.Throws<ArgumentOutOfRangeException>(() => preference.Set((ThemeMode)55));
        Assert.Equal(ThemeMode.System, preference.Mode);
    }
}
