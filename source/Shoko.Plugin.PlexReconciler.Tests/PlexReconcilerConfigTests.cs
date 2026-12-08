using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Abstractions.Plugin.Enums;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PlexReconcilerConfigTests
{
    private static PropertyInfo Prop(string name) => typeof(PlexReconcilerConfig).GetProperty(name)!;

    // Shoko 6.0.1 refuses to register settings with a list of objects whose item type has no [Key] member:
    // "Inline lists must have a primary key set". Lists of plain values (ints, strings) need none.
    [Fact]
    public void EveryListOfObjectsHasAKeyOnItsItemType()
    {
        var missing = new List<string>();
        foreach (var property in typeof(PlexReconcilerConfig).GetProperties())
        {
            var type = property.PropertyType;
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>))
            {
                continue;
            }

            var item = type.GetGenericArguments()[0];
            var isPlainValue = item.IsPrimitive || item.IsEnum || item == typeof(string) || item == typeof(Guid);
            if (!isPlainValue && !item.GetProperties().Any(p => p.GetCustomAttribute<KeyAttribute>(inherit: true) is not null))
            {
                missing.Add($"{property.Name} ({item.Name})");
            }
        }

        Assert.Empty(missing);
    }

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

    // A stored value above the effective limit must still load after an upgrade: the runtime clamps it.
    [Theory]
    [InlineData(nameof(PlexReconcilerConfig.PollMinutes))]
    [InlineData(nameof(PlexReconcilerConfig.SnapshotMaxAgeHours))]
    [InlineData(nameof(PlexReconcilerConfig.MaxWrites))]
    public void NumbersHaveNoUpperBoundInTheSchema(string name)
    {
        var range = Prop(name).GetCustomAttribute<RangeAttribute>()!;
        Assert.Equal(int.MaxValue, range.Maximum);
        Assert.True(range.IsValid(int.MaxValue));
    }

    [Fact]
    public void ThePollCeilingIsSevenDaysAndFitsAPeriodicTimer()
    {
        Assert.Equal(7 * 24 * 60, PlexReconcilerConfig.MaxPollMinutes);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(PlexReconcilerConfig.MaxPollMinutes));
    }

    [Fact]
    public void PollIntervalRequiresARestart() =>
        Assert.NotNull(Prop(nameof(PlexReconcilerConfig.PollMinutes)).GetCustomAttribute<RequiresRestartAttribute>());

    [Fact]
    public void AFreshConfigurationStartsNothingAutomatically()
    {
        var c = new PlexReconcilerConfig();
        Assert.Equal("", c.PlexUrl);
        Assert.Equal("", c.PlexToken);
        Assert.True(Guid.TryParse(c.PlexClientIdentifier, out _));
        Assert.Empty(c.PlexSections);
        Assert.Empty(c.PathMap);
        Assert.Equal(26, c.SnapshotMaxAgeHours);
        Assert.Equal(500, c.MaxWrites);
        Assert.Equal(0, c.PollMinutes);
        Assert.False(c.EnableR1EventTrigger);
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

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Errors(PlexReconcilerConfig config) =>
        PlexReconcilerConfig.Validate(config, null!, null!);

    [Fact]
    public void AFreshConfigurationIsValid() => Assert.Empty(Errors(new PlexReconcilerConfig()));

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(PlexReconcilerConfig.MaxPollMinutes, true)]
    [InlineData(PlexReconcilerConfig.MaxPollMinutes + 1, true)]
    [InlineData(int.MaxValue, true)]
    public void OnlyANegativePollIntervalIsRejected(int minutes, bool valid) =>
        Assert.Equal(valid, !Errors(new PlexReconcilerConfig { PollMinutes = minutes }).ContainsKey(nameof(PlexReconcilerConfig.PollMinutes)));

    [Theory]
    [InlineData(-5, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(365 * 24 + 1, true)]
    [InlineData(int.MaxValue, true)]
    public void OnlyASnapshotMaxAgeBelowOneIsRejected(int hours, bool valid) =>
        Assert.Equal(valid, !Errors(new PlexReconcilerConfig { SnapshotMaxAgeHours = hours }).ContainsKey(nameof(PlexReconcilerConfig.SnapshotMaxAgeHours)));

    [Fact]
    public void AConfigurationThatLoadedBeforeTheStricterChecksStillLoads()
    {
        var stored = new PlexReconcilerConfig
        {
            PollMinutes = int.MaxValue,
            SnapshotMaxAgeHours = int.MaxValue,
            MaxWrites = int.MaxValue,
            PathMap = [new Domain.PathMapEntry("", ""), new Domain.PathMapEntry("/plex", "/shoko"), null!],
        };
        Assert.Empty(Errors(stored));
    }

    [Fact]
    public void ThePollIntervalDescriptionNamesTheEffectiveLimit() =>
        Assert.Contains(
            "above 7 days are treated as 7 days",
            Prop(nameof(PlexReconcilerConfig.PollMinutes)).GetCustomAttribute<DisplayAttribute>()!.Description);

    [Fact]
    public void NegativeMaxWritesIsRejected()
    {
        Assert.Contains(nameof(PlexReconcilerConfig.MaxWrites), Errors(new PlexReconcilerConfig { MaxWrites = -1 }).Keys);
        Assert.Empty(Errors(new PlexReconcilerConfig { MaxWrites = 0 }));
    }

    // The matcher skips a row without a prefix on either side, and the old validation let such rows be saved.
    [Theory]
    [InlineData("/plex", "/shoko")]
    [InlineData("", "/shoko")]
    [InlineData("/plex", "")]
    [InlineData("  ", "/shoko")]
    [InlineData(null, "/shoko")]
    [InlineData("/plex", null)]
    public void PathMapRowsWithABlankPrefixAreAccepted(string? plex, string? shoko)
    {
        var config = new PlexReconcilerConfig { PathMap = [new Domain.PathMapEntry(plex!, shoko!)] };
        Assert.Empty(Errors(config));
    }

    [Fact]
    public void ANullPathMapRowAndANullListAreAccepted()
    {
        Assert.Empty(Errors(new PlexReconcilerConfig { PathMap = [null!] }));
        Assert.Empty(Errors(new PlexReconcilerConfig { PathMap = null! }));
    }

    [Fact]
    public void TheWebhookTokenDescriptionSaysAnEmptyTokenDisablesTheWebhook()
    {
        var text = Prop(nameof(PlexReconcilerConfig.WebhookToken)).GetCustomAttribute<DisplayAttribute>()!.Description!;
        Assert.Contains("X-Pxar-Token", text);
        Assert.Contains("the webhook is disabled", text);
    }

    [Fact]
    public void DescriptionsDoNotUseUnexplainedRuleCodesOrEmDashes()
    {
        foreach (var property in typeof(PlexReconcilerConfig).GetProperties())
        {
            if (property.GetCustomAttribute<DisplayAttribute>() is not { } display)
                continue;
            Assert.DoesNotContain("R2", display.Name);
            Assert.DoesNotContain(((char)0x2014).ToString(), display.Description); // em-dash
            Assert.DoesNotContain("R1", display.Description);
            Assert.DoesNotContain("R2", display.Description);
        }
    }

    [Fact]
    public void PluginExposesTheSingleAdminPage()
    {
        var page = Assert.Single(new Plugin().GetPages());
        Assert.Equal(new Plugin().Name, page.Name);
        Assert.Equal("Plex AniDB Reconciler", page.Name);
        Assert.Equal("/pxar/session", page.Url);
        Assert.True(page.CanEmbed);
        Assert.Equal(PluginPageVisibility.Admin, page.Visibility);
    }
}
