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

    [Fact]
    public void ANewWebhookTokenIsThirtyTwoLowercaseHexCharactersAndDiffersEachTime()
    {
        var first = PlexReconcilerConfig.NewWebhookToken();
        Assert.Matches("^[0-9a-f]{32}$", first);
        Assert.NotEqual(first, PlexReconcilerConfig.NewWebhookToken());
        Assert.Matches("^[0-9a-f]{32}$", new PlexReconcilerConfig().WebhookToken);
    }

    [Theory]
    [InlineData(nameof(PlexReconcilerConfig.PlexUrl))]
    [InlineData(nameof(PlexReconcilerConfig.PlexClientIdentifier))]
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
        Assert.Equal(500, c.MaxWrites);
        Assert.Equal(0, c.PollMinutes);
        Assert.False(c.EnableR1EventTrigger);
        Assert.False(c.SyncResumePositions);
        Assert.Equal(32, c.WebhookToken.Length);
        Assert.Null(c.ShokoUserId);
    }

    [Fact]
    public void TheResumePositionSettingSaysWhatIsCopied()
    {
        var display = Prop(nameof(PlexReconcilerConfig.SyncResumePositions)).GetCustomAttribute<DisplayAttribute>()!;
        Assert.Equal("Sync resume positions", display.Name);
        Assert.Equal("Copy the position of a half-watched episode or film between Plex and Shoko, in every full run and soon after a save in Shoko or, with the Plex webhook, a pause or stop in Plex. Paired users: from Plex to Shoko only, and only with the webhook.", display.Description);
    }

    [Fact]
    public void SectionItemsBelowOneAreRejected()
    {
        var ok = new ReconcileRules { PlexSections = [1, 4] };
        var bad = new ReconcileRules { PlexSections = [4, 0, -2] };
        var nullSections = new ReconcileRules { PlexSections = null! };
        Assert.Empty(ReconcileRules.Validate(ok, null!, null!));
        Assert.Empty(ReconcileRules.Validate(nullSections, null!, null!));
        Assert.Contains(nameof(ReconcileRules.PlexSections), ReconcileRules.Validate(bad, null!, null!).Keys);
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

    // The setting was removed because it never had an effect. Shoko leaves a configuration document open and reads
    // it with unknown members ignored (MissingMemberHandling.Ignore), so a file written by rc.10 still loads, and
    // a file written without the key loads in rc.10 with the default it always had.
    [Theory]
    [InlineData(26)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(int.MaxValue)]
    public void AStoredConfigurationThatStillHasTheRemovedKeyLoads(int hours)
    {
        var json = $$"""{ "PlexUrl": "http://plex:32400", "SnapshotMaxAgeHours": {{hours}}, "MaxWrites": 7 }""";

        var viaSystemText = System.Text.Json.JsonSerializer.Deserialize<PlexReconcilerConfig>(json)!;
        var viaNewtonsoft = Newtonsoft.Json.JsonConvert.DeserializeObject<PlexReconcilerConfig>(
            json, new Newtonsoft.Json.JsonSerializerSettings { MissingMemberHandling = Newtonsoft.Json.MissingMemberHandling.Ignore })!;

        foreach (var loaded in new[] { viaSystemText, viaNewtonsoft })
        {
            Assert.Equal("http://plex:32400", loaded.PlexUrl);
            Assert.Equal(7, loaded.MaxWrites);
            Assert.Empty(Errors(loaded));
        }
    }

    [Fact]
    public void TheSavedConfigurationNoLongerHasTheRemovedKey()
    {
        Assert.Null(typeof(PlexReconcilerConfig).GetProperty("SnapshotMaxAgeHours"));
        Assert.DoesNotContain("SnapshotMaxAgeHours", System.Text.Json.JsonSerializer.Serialize(new PlexReconcilerConfig()));
    }

    [Fact]
    public void AConfigurationThatLoadedBeforeTheStricterChecksStillLoads()
    {
        var stored = new PlexReconcilerConfig
        {
            PollMinutes = int.MaxValue,
            MaxWrites = int.MaxValue,
        };
        Assert.Empty(Errors(stored));
        Assert.Empty(ReconcileRules.Validate(
            new ReconcileRules { PathMap = [new Domain.PathMapEntry("", ""), new Domain.PathMapEntry("/plex", "/shoko"), null!] },
            null!,
            null!));
    }

    [Fact]
    public void TheWriteCapDescriptionCountsResumePositions() =>
        Assert.Contains(
            "resume positions copied",
            Prop(nameof(PlexReconcilerConfig.MaxWrites)).GetCustomAttribute<DisplayAttribute>()!.Description);

    [Fact]
    public void TheShokoUserDescriptionIsAboutThePlexOwner() =>
        Assert.Equal(
            "The Shoko user the Plex owner syncs with: its watch data is read and written. Empty uses the first admin user. Other people are paired on the plugin's Users page.",
            Prop(nameof(PlexReconcilerConfig.ShokoUserId)).GetCustomAttribute<DisplayAttribute>()!.Description);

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
        var rules = new ReconcileRules { PathMap = [new Domain.PathMapEntry(plex!, shoko!)] };
        Assert.Empty(ReconcileRules.Validate(rules, null!, null!));
    }

    [Fact]
    public void ANullPathMapRowAndANullListAreAccepted()
    {
        Assert.Empty(ReconcileRules.Validate(new ReconcileRules { PathMap = [null!] }, null!, null!));
        Assert.Empty(ReconcileRules.Validate(new ReconcileRules { PathMap = null! }, null!, null!));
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
        foreach (var property in typeof(PlexReconcilerConfig).GetProperties().Concat(typeof(ReconcileRules).GetProperties()))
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
    public void PluginExposesOneDistinctAdminPagePerView()
    {
        var pages = new Plugin().GetPages();
        // Shoko de-duplicates pages by name and by address, so each must be unique to keep every entry in the sidebar.
        Assert.Equal(pages.Count, pages.Select(p => p.Name).Distinct().Count());
        Assert.Equal(pages.Count, pages.Select(p => p.Url).Distinct().Count());
        Assert.All(pages, p => Assert.StartsWith("/pxar/session?to=", p.Url, StringComparison.Ordinal));
        Assert.All(pages, p => Assert.True(p.CanEmbed));
        Assert.All(pages, p => Assert.Equal(PluginPageVisibility.Admin, p.Visibility));
    }
}
