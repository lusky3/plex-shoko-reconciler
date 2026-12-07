using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Abstractions.Plugin.Enums;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PlexReconcilerConfigTests
{
    private static PropertyInfo Prop(string name) => typeof(PlexReconcilerConfig).GetProperty(name)!;

    [Theory]
    [InlineData(nameof(PlexReconcilerConfig.PlexToken))]
    [InlineData(nameof(PlexReconcilerConfig.WebhookToken))]
    public void SecretsAreMaskedPasswords(string name) =>
        Assert.Equal(DataType.Password, Prop(name).GetCustomAttribute<DataTypeAttribute>()?.DataType);

    [Theory]
    [InlineData(nameof(PlexReconcilerConfig.PlexUrl))]
    [InlineData(nameof(PlexReconcilerConfig.PlexClientIdentifier))]
    [InlineData(nameof(PlexReconcilerConfig.PlexSections))]
    [InlineData(nameof(PlexReconcilerConfig.PathMap))]
    [InlineData(nameof(PlexReconcilerConfig.R2bPolicy))]
    [InlineData(nameof(PlexReconcilerConfig.EnableR1EventTrigger))]
    [InlineData(nameof(PlexReconcilerConfig.ShokoUserId))]
    public void NonSecretsAreNotPasswords(string name)
    {
        Assert.Null(Prop(name).GetCustomAttribute<DataTypeAttribute>());
        Assert.False(string.IsNullOrWhiteSpace(Prop(name).GetCustomAttribute<DisplayAttribute>()?.Description));
    }

    [Theory]
    [InlineData(nameof(PlexReconcilerConfig.MaxWrites), 0)]
    [InlineData(nameof(PlexReconcilerConfig.PollMinutes), 0)]
    [InlineData(nameof(PlexReconcilerConfig.SnapshotMaxAgeHours), 1)]
    public void NumbersHaveRanges(string name, int minimum)
    {
        var range = Prop(name).GetCustomAttribute<RangeAttribute>()!;
        Assert.Equal(minimum, range.Minimum);
        Assert.False(range.IsValid(minimum - 1));
        Assert.True(range.IsValid(minimum));
    }

    [Fact]
    public void PollIntervalRequiresARestart() =>
        Assert.NotNull(Prop(nameof(PlexReconcilerConfig.PollMinutes)).GetCustomAttribute<RequiresRestartAttribute>());

    [Fact]
    public void DefaultsAreUnchanged()
    {
        var c = new PlexReconcilerConfig();
        Assert.Equal("", c.PlexUrl);
        Assert.Equal("", c.PlexToken);
        Assert.True(Guid.TryParse(c.PlexClientIdentifier, out _));
        Assert.Empty(c.PlexSections);
        Assert.Empty(c.PathMap);
        Assert.Equal(26, c.SnapshotMaxAgeHours);
        Assert.Equal(500, c.MaxWrites);
        Assert.Equal(15, c.PollMinutes);
        Assert.True(c.EnableR1EventTrigger);
        Assert.Equal(32, c.WebhookToken.Length);
        Assert.Null(c.ShokoUserId);
    }

    [Fact]
    public void SectionItemsBelowOneAreRejected()
    {
        var ok = new PlexReconcilerConfig { PlexSections = [1, 4] };
        var bad = new PlexReconcilerConfig { PlexSections = [4, 0, -2] };
        var nullSections = new PlexReconcilerConfig { PlexSections = null! };
        Assert.Empty(PlexReconcilerConfig.Validate(ok, null!, null!));
        Assert.Empty(PlexReconcilerConfig.Validate(nullSections, null!, null!));
        Assert.Contains(nameof(PlexReconcilerConfig.PlexSections), PlexReconcilerConfig.Validate(bad, null!, null!).Keys);
    }

    [Fact]
    public void PluginExposesTheSingleAdminPage()
    {
        var page = Assert.Single(new Plugin().GetPages());
        Assert.Equal(new Plugin().Name, page.Name);
        Assert.Equal("Plex AniDB Reconciler", page.Name);
        Assert.Equal("/pxar", page.Url);
        Assert.True(page.CanEmbed);
        Assert.Equal(PluginPageVisibility.Admin, page.Visibility);
    }
}
