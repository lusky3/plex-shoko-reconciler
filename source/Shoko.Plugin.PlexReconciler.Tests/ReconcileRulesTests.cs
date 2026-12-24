using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>A <see cref="ConfigurationInfo"/> the way Shoko describes a registered configuration, with only what the plugin reads.</summary>
internal static class TestConfigurationInfo
{
    public static ConfigurationInfo For<TConfig>(IConfigurationService service, string? path) => new(service)
    {
        ID = Guid.NewGuid(),
        Path = path,
        Name = typeof(TConfig).Name,
        Description = "",
        Type = typeof(TConfig),
        ContextualType = null!,
        Schema = null!,
        PluginInfo = null!,
        HasCustomActions = false,
        HasCustomNewFactory = false,
        HasCustomValidation = false,
        HasCustomSave = false,
        HasCustomLoad = false,
        HasLiveEdit = false,
    };
}

public sealed class ReconcileRulesTests : IDisposable
{
    private readonly TempDirectory _tmp = new();

    public void Dispose() => _tmp.Dispose();

    /// <summary>Shoko's configuration service, with the visible configuration stored at <paramref name="path"/>.</summary>
    private static IConfigurationService ServiceWithVisibleConfigAt(string? path)
    {
        var service = new Mock<IConfigurationService>();
        service.Setup(s => s.GetConfigurationInfo<PlexReconcilerConfig>())
            .Returns(() => TestConfigurationInfo.For<PlexReconcilerConfig>(service.Object, path));
        return service.Object;
    }

    private static ReconcileRules NewFrom(string? path) =>
        ReconcileRules.New(ServiceWithVisibleConfigAt(path), Mock.Of<IPluginManager>());

    private static void AssertDefaults(ReconcileRules rules)
    {
        Assert.Empty(rules.PlexSections);
        Assert.Empty(rules.PathMap);
        Assert.Equal(R2bPolicy.Record, rules.R2bPolicy);
        Assert.Empty(rules.UserMappings);
    }

    // The rc.3 file as Shoko 6.0.0 writes it: System.Text.Json, property names as declared, enums as their names.
    private const string LegacyFile = """
        {
          "$schema": "https://localhost/api/v3/Configuration/abc/Schema",
          "PlexUrl": "http://plex:32400",
          "PlexToken": "secret",
          "PlexClientIdentifier": "0b8f2c4e-1111-2222-3333-444455556666",
          "PlexSections": [4, 7],
          "PathMap": [
            { "PlexPrefix": "/data/anime", "ShokoPrefix": "/mnt/anime" },
            { "PlexPrefix": "", "ShokoPrefix": "" }
          ],
          "R2bPolicy": "Ignore",
          "SnapshotMaxAgeHours": 26,
          "MaxWrites": 500,
          "PollMinutes": 0,
          "EnableR1EventTrigger": false,
          "WebhookToken": "abc",
          "ShokoUserId": null
        }
        """;

    [Fact]
    public void New_CopiesLegacyValuesFromTheVisibleConfig()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(path, LegacyFile);

        var rules = NewFrom(path);

        Assert.Equal([4, 7], rules.PlexSections);
        Assert.Equal([new PathMapEntry("/data/anime", "/mnt/anime"), new PathMapEntry("", "")], rules.PathMap);
        Assert.Equal(R2bPolicy.Ignore, rules.R2bPolicy);
    }

    [Fact]
    public void New_UsesDefaultsWhenNoLegacyFile()
    {
        AssertDefaults(NewFrom(_tmp.File("missing.json")));
        AssertDefaults(NewFrom(null));
    }

    [Fact]
    public void New_UsesDefaultsWhenLegacyJsonIsUnreadable()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(path, "{ not json");
        AssertDefaults(NewFrom(path));

        File.WriteAllText(path, "[1, 2]");
        AssertDefaults(NewFrom(path));
    }

    [Fact]
    public void New_UsesDefaultsWhenTheLegacyKeysAreMissing()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(path, """{ "PlexUrl": "http://plex:32400" }""");
        AssertDefaults(NewFrom(path));
    }

    [Fact]
    public void New_KeepsTheLegacyKeysItCanReadWhenOneIsBroken()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(path, """{ "PlexSections": "four", "PathMap": [{ "PlexPrefix": "/a", "ShokoPrefix": "/b" }], "R2bPolicy": "Nonsense" }""");

        var rules = NewFrom(path);

        Assert.Empty(rules.PlexSections);
        Assert.Equal([new PathMapEntry("/a", "/b")], rules.PathMap);
        Assert.Equal(R2bPolicy.Record, rules.R2bPolicy);
    }

    [Fact]
    public void New_ReadsTheReWatchRuleStoredAsANumber()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(path, $$"""{ "R2bPolicy": {{(int)R2bPolicy.Ignore}} }""");

        Assert.Equal(R2bPolicy.Ignore, NewFrom(path).R2bPolicy);

        File.WriteAllText(path, """{ "R2bPolicy": 99 }""");
        Assert.Equal(R2bPolicy.Record, NewFrom(path).R2bPolicy);
    }

    // Shoko 6.0.0 matches property names ignoring case when it reads a configuration, so New does too.
    [Fact]
    public void New_ReadsCamelCaseKeys()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(path, """
            {
              "plexSections": [5],
              "pathMap": [{ "plexPrefix": "/data/anime", "shokoPrefix": "/mnt/anime" }],
              "r2bPolicy": "ignore"
            }
            """);

        var rules = NewFrom(path);

        Assert.Equal([5], rules.PlexSections);
        Assert.Equal([new PathMapEntry("/data/anime", "/mnt/anime")], rules.PathMap);
        Assert.Equal(R2bPolicy.Ignore, rules.R2bPolicy);
    }

    [Fact]
    public void New_KeepsANullPathMapRowAsShokoWouldLoadIt()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(path, """{ "PathMap": [null, { "PlexPrefix": "/a", "ShokoPrefix": "/b" }] }""");

        var rules = NewFrom(path);

        // The rules accept a null row (the matcher skips it), so it is carried over rather than losing the others.
        Assert.Equal([null!, new PathMapEntry("/a", "/b")], rules.PathMap);
        Assert.Empty(Errors(rules));
    }

    [Fact]
    public void New_DropsLibraryIdsShokoWouldRefuseToSave()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(path, """{ "PlexSections": [0, 4, -1] }""");

        Assert.Equal([4], NewFrom(path).PlexSections);
    }

    [Fact]
    public void New_UsesDefaultsWhenShokoCannotNameTheVisibleConfig()
    {
        var service = new Mock<IConfigurationService>();
        service.Setup(s => s.GetConfigurationInfo<PlexReconcilerConfig>()).Throws(new InvalidOperationException("not registered"));

        AssertDefaults(ReconcileRules.New(service.Object, Mock.Of<IPluginManager>()));
    }

    [Fact]
    public void RulesAreNotVisibleInShokosSettings()
    {
        Assert.False(typeof(IVisibleConfiguration).IsAssignableFrom(typeof(ReconcileRules)));
        Assert.True(typeof(IConfigurationWithNewFactory<ReconcileRules>).IsAssignableFrom(typeof(ReconcileRules)));
    }

    [Theory]
    [InlineData(nameof(ReconcileRules.PlexSections))]
    [InlineData(nameof(ReconcileRules.PathMap))]
    [InlineData(nameof(ReconcileRules.R2bPolicy))]
    [InlineData(nameof(ReconcileRules.UserMappings))]
    [InlineData(nameof(ReconcileRules.ConfirmedSections))]
    [InlineData(nameof(ReconcileRules.ConfirmedServer))]
    public void RulesAreDescribedAndNotPasswords(string name)
    {
        var property = typeof(ReconcileRules).GetProperty(name)!;
        Assert.Null(property.GetCustomAttribute<DataTypeAttribute>());
        Assert.False(string.IsNullOrWhiteSpace(property.GetCustomAttribute<DisplayAttribute>()?.Description));
    }

    [Fact]
    public void RulesStartEmptyAndRecordReWatches()
    {
        var rules = new ReconcileRules();
        AssertDefaults(rules);
        Assert.Empty(Errors(rules));
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Errors(ReconcileRules rules) =>
        ReconcileRules.Validate(rules, null!, null!);

    [Fact]
    public void RulesRejectLibraryIdsBelowOne()
    {
        Assert.Empty(Errors(new ReconcileRules { PlexSections = [1, 4] }));
        Assert.Empty(Errors(new ReconcileRules { PlexSections = null! }));
        var errors = Errors(new ReconcileRules { PlexSections = [4, 0, -2] });
        Assert.Equal(["Every Plex library id must be at least 1."], errors[nameof(ReconcileRules.PlexSections)]);
    }

    // A number the enum does not define can be stored by hand; the planner refuses it, so every run would throw.
    [Theory]
    [InlineData(2)]
    [InlineData(-1)]
    [InlineData(99)]
    public void RulesRejectAReWatchRuleThatIsNotDefined(int stored)
    {
        var errors = Errors(new ReconcileRules { R2bPolicy = (R2bPolicy)stored });

        var message = Assert.Single(errors[nameof(ReconcileRules.R2bPolicy)]);
        Assert.Equal("The re-watch rule must be one of: Record, Ignore.", message);
    }

    [Fact]
    public void RulesAcceptEveryDefinedReWatchRule() =>
        Assert.All(Enum.GetValues<R2bPolicy>(), policy => Assert.Empty(Errors(new ReconcileRules { R2bPolicy = policy })));

    [Fact]
    public void RulesAcceptPathMapRowsTheMatcherSkips()
    {
        Assert.Empty(Errors(new ReconcileRules { PathMap = [new PathMapEntry("", ""), null!] }));
        Assert.Empty(Errors(new ReconcileRules { PathMap = null! }));
    }

    [Fact]
    public void RulesStoredWithoutPairsLoadWithNone()
    {
        var rules = JsonSerializer.Deserialize<ReconcileRules>("""{ "PlexSections": [4] }""")!;

        Assert.Empty(rules.UserMappings);
    }

    [Fact]
    public void StoredRulesWithoutConfirmedLibrariesLoadAsNone()
    {
        var rules = JsonSerializer.Deserialize<ReconcileRules>("""{ "PlexSections": [4, 7] }""")!;

        Assert.Equal([4, 7], rules.PlexSections);
        Assert.Empty(rules.ConfirmedSections);
        Assert.Equal("", rules.ConfirmedServer);

        rules.ConfirmedServer = "http://plex:32400";
        Assert.Equal("http://plex:32400", JsonSerializer.Deserialize<ReconcileRules>(JsonSerializer.Serialize(rules))!.ConfirmedServer);
        rules.ConfirmedSections = [4, 7];
        Assert.Equal([4, 7], JsonSerializer.Deserialize<ReconcileRules>(JsonSerializer.Serialize(rules))!.ConfirmedSections);
    }

    // A hand-edited file can hold a null list or null entries.
    [Fact]
    public void RulesAcceptANullPairListAndNullPairs()
    {
        Assert.Empty(Errors(new ReconcileRules { UserMappings = null! }));
        Assert.Empty(Errors(new ReconcileRules { UserMappings = [null!, null!, new UserMapping(20, "partner", 3)] }));
    }

    [Fact]
    public void RulesAcceptDistinctPairs() =>
        Assert.Empty(Errors(new ReconcileRules { UserMappings = [new UserMapping(20, "partner", 3), new UserMapping(30, "kid", 4)] }));

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-5)]
    public void RulesRejectAPairWithAnAccountIdBelowTwo(long accountId)
    {
        var errors = Errors(new ReconcileRules { UserMappings = [new UserMapping(accountId, "partner", 3)] });

        Assert.Equal(
            ["Every paired Plex account id must be at least 2 (id 1 is the Plex owner)."],
            errors[nameof(ReconcileRules.UserMappings)]);
    }

    [Fact]
    public void RulesRejectOnePlexAccountPairedTwice()
    {
        var errors = Errors(new ReconcileRules { UserMappings = [new UserMapping(20, "partner", 3), new UserMapping(20, "partner", 4)] });

        Assert.Equal(["A Plex account can be paired only once."], errors[nameof(ReconcileRules.UserMappings)]);
    }

    [Fact]
    public void RulesRejectOneShokoUserPairedTwice()
    {
        var errors = Errors(new ReconcileRules { UserMappings = [new UserMapping(20, "partner", 3), new UserMapping(30, "kid", 3)] });

        Assert.Equal(["A Shoko user can be paired only once."], errors[nameof(ReconcileRules.UserMappings)]);
    }

    [Fact]
    public void APairNamesTheUserItSyncs() =>
        Assert.Equal(new SyncUser(20, "partner", 3), new UserMapping(20, "partner", 3).ToUser());

    [Fact]
    public void APairWithoutANameIsCalledByItsAccountId()
    {
        UserMapping[] pairs = [new(20, null!, 3), new(30, " ", 4), new(40, "", 5)];

        Assert.Equal(new SyncUser(20, "", 3), pairs[0].ToUser());
        Assert.Equal(new SyncUser(30, " ", 4), pairs[1].ToUser());
        Assert.Equal(["Plex account 20", "Plex account 30", "Plex account 40"], UserMapping.ToUsers(pairs).Select(u => u.Name));
        Assert.Equal([3, 4, 5], UserMapping.ToUsers(pairs).Select(u => u.ShokoUserId));
    }

    [Fact]
    public void OnlyNamesThatLookTheSameGetTheAccountId()
    {
        UserMapping[] pairs = [new(20, "sam", 3), new(30, " sam ", 4), new(40, "Sam", 5), new(50, " kid", 6)];

        Assert.Equal(["sam (id 20)", "sam (id 30)", "Sam", " kid"], UserMapping.ToUsers(pairs).Select(u => u.Name));
    }

    [Fact]
    public void ThePairAndItsUserPrintWithoutTheAccountName()
    {
        var pair = new UserMapping(20, "partner", 3);

        Assert.Equal("UserMapping { PlexAccountId = 20, ShokoUserId = 3 }", pair.ToString());
        Assert.Equal("SyncUser { PlexAccountId = 20, ShokoUserId = 3 }", pair.ToUser().ToString());
        Assert.DoesNotContain("partner", new LeftOutUser(pair.ToUser(), "user_read_failed", "PlexException").ToString());
    }

    // Shoko-WebUI 2.6.1 draws booleans, numbers, strings and passwords; a list or an enum shows "Unsupported element type".
    [Fact]
    public void VisibleConfigHasOnlyTypesWebUi261Renders()
    {
        Type[] drawn =
        [
            typeof(bool), typeof(string), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int),
            typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal),
        ];
        var undrawable = typeof(PlexReconcilerConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => !drawn.Contains(Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType))
            .Where(p => p.GetCustomAttribute<DataTypeAttribute>()?.DataType != DataType.Password)
            .Select(p => $"{p.Name} ({p.PropertyType.Name})")
            .ToList();

        Assert.Empty(undrawable);
    }

    // Shoko 6.0.1 refuses to register settings with a list of objects whose item type has no [Key] member:
    // "Inline lists must have a primary key set". Lists of plain values (ints, strings) need none.
    [Fact]
    public void EveryListOfObjectsHasAKeyOnItsItemType()
    {
        var missing = new List<string>();
        foreach (var property in typeof(ReconcileRules).GetProperties().Concat(typeof(PlexReconcilerConfig).GetProperties()))
        {
            var type = property.PropertyType;
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>))
                continue;

            var item = type.GetGenericArguments()[0];
            var isPlainValue = item.IsPrimitive || item.IsEnum || item == typeof(string) || item == typeof(Guid);
            if (!isPlainValue && !item.GetProperties().Any(p => p.GetCustomAttribute<KeyAttribute>(inherit: true) is not null))
                missing.Add($"{property.Name} ({item.Name})");
        }

        Assert.Empty(missing);
        Assert.Contains(typeof(ReconcileRules).GetProperties(), p => p.PropertyType == typeof(List<PathMapEntry>));
    }

    /// <summary>The container Shoko builds from the plugin's registrations, around <paramref name="service"/>.</summary>
    private static ServiceProvider Container(IConfigurationService service, string dataPath)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(dataPath);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);
        services.AddSingleton(Mock.Of<IVideoService>());
        services.AddSingleton(Mock.Of<IMylistService>());
        services.AddSingleton(Mock.Of<IUserService>());
        services.AddSingleton(Mock.Of<IUserDataService>());
        Plugin.RegisterServices(services, paths.Object);
        return services.BuildServiceProvider();
    }

    // Shoko serializes the visible configuration from the loaded object when it saves, so the three keys it no
    // longer declares are dropped then. The rules have to be created (copying them) before that can happen. Setup
    // runs before Shoko starts the web host and the hosted services, so nothing else of the plugin runs earlier.
    [Fact]
    public void Setup_LoadsRulesBeforeAnythingSavesTheVisibleConfig()
    {
        using var tmp = new TempDirectory();
        var calls = new List<string>();
        var service = new Mock<IConfigurationService>();
        var visibleInfo = TestConfigurationInfo.For<PlexReconcilerConfig>(service.Object, tmp.File("plex-reconciler.json"));
        var rulesInfo = TestConfigurationInfo.For<ReconcileRules>(service.Object, tmp.File("reconcile-rules.json"));
        service.Setup(s => s.GetConfigurationInfo<PlexReconcilerConfig>()).Returns(visibleInfo);
        service.Setup(s => s.GetConfigurationInfo<ReconcileRules>()).Returns(rulesInfo);
        service.Setup(s => s.CreateProvider<PlexReconcilerConfig>())
            .Returns(() => new ConfigurationProvider<PlexReconcilerConfig>(service.Object));
        service.Setup(s => s.CreateProvider<ReconcileRules>())
            .Returns(() => new ConfigurationProvider<ReconcileRules>(service.Object));
        service.Setup(s => s.Load(visibleInfo, It.IsAny<bool>()))
            .Callback(() => calls.Add("load visible"))
            .Returns(new PlexReconcilerConfig());
        service.Setup(s => s.Load(rulesInfo, It.IsAny<bool>()))
            .Callback(() => calls.Add("load rules"))
            .Returns(new ReconcileRules());
        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);

        Assert.Equal("load rules", calls.FirstOrDefault());
        // Every call Setup made on Shoko's configuration service, whichever Save overload it might use.
        Assert.DoesNotContain(service.Invocations, i => i.Method.Name == nameof(IConfigurationService.Save));
        Assert.Contains(service.Invocations, i => i.Method.Name == nameof(IConfigurationService.Load));
    }

    [Fact]
    public void SetupDoesNotFailShokosStartWhenTheRulesCannotBeLoaded()
    {
        using var tmp = new TempDirectory();
        var service = new Mock<IConfigurationService>();
        service.Setup(s => s.CreateProvider<PlexReconcilerConfig>())
            .Returns(() => new ConfigurationProvider<PlexReconcilerConfig>(service.Object));
        service.Setup(s => s.CreateProvider<ReconcileRules>())
            .Returns(() => new ConfigurationProvider<ReconcileRules>(service.Object));
        service.Setup(s => s.Load(It.IsAny<ConfigurationInfo>(), It.IsAny<bool>())).Throws(new InvalidOperationException("unreadable"));

        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);
    }

    /// <summary>
    /// Shoko's configuration service over real files in <paramref name="tmp"/>: the rules load runs
    /// <paramref name="loadRules"/>, which by default does what Shoko does without a rules file (calls New).
    /// </summary>
    private static (Mock<IConfigurationService> Service, string VisiblePath, string RulesPath) ShokoOver(
        TempDirectory tmp, Func<IConfigurationService, ReconcileRules>? loadRules = null)
    {
        var service = new Mock<IConfigurationService>();
        var visiblePath = tmp.File("plex-reconciler.json");
        var rulesPath = tmp.File("reconcile-rules.json");
        var visibleInfo = TestConfigurationInfo.For<PlexReconcilerConfig>(service.Object, visiblePath);
        var rulesInfo = TestConfigurationInfo.For<ReconcileRules>(service.Object, rulesPath);
        service.Setup(s => s.GetConfigurationInfo<PlexReconcilerConfig>()).Returns(visibleInfo);
        service.Setup(s => s.GetConfigurationInfo<ReconcileRules>()).Returns(rulesInfo);
        service.Setup(s => s.CreateProvider<PlexReconcilerConfig>())
            .Returns(() => new ConfigurationProvider<PlexReconcilerConfig>(service.Object));
        service.Setup(s => s.CreateProvider<ReconcileRules>())
            .Returns(() => new ConfigurationProvider<ReconcileRules>(service.Object));
        service.Setup(s => s.Load(visibleInfo, It.IsAny<bool>())).Returns(new PlexReconcilerConfig());
        service.Setup(s => s.Load(rulesInfo, It.IsAny<bool>()))
            .Returns(() => (loadRules ?? (cs => ReconcileRules.New(cs, Mock.Of<IPluginManager>())))(service.Object));
        return (service, visiblePath, rulesPath);
    }

    [Fact]
    public void Setup_BacksUpLegacyKeysBeforeLoadingRules()
    {
        using var tmp = new TempDirectory();
        string? backupAtLoad = null;
        var (service, visible, _) = ShokoOver(tmp, _ =>
        {
            var backup = tmp.File("plex-reconciler.legacy-rules.json");
            backupAtLoad = File.Exists(backup) ? File.ReadAllText(backup) : null;
            return new ReconcileRules();
        });
        File.WriteAllText(visible, LegacyFile);
        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);

        Assert.NotNull(backupAtLoad);
        using var backup = JsonDocument.Parse(backupAtLoad);
        var keys = backup.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal([nameof(ReconcileRules.PlexSections), nameof(ReconcileRules.PathMap), nameof(ReconcileRules.R2bPolicy)], keys);
        Assert.Equal([4, 7], backup.RootElement.GetProperty(nameof(ReconcileRules.PlexSections)).Deserialize<int[]>()!);
        Assert.Equal("Ignore", backup.RootElement.GetProperty(nameof(ReconcileRules.R2bPolicy)).GetString());
    }

    // The visible file holds the Plex and webhook tokens in plain text. The backup is kept, so it must not copy them:
    // removing the Plex token or rotating the webhook token would otherwise leave the old secret on disk.
    [Fact]
    public void Setup_BackupHoldsOnlyTheThreeRuleSettings()
    {
        using var tmp = new TempDirectory();
        var (service, visible, _) = ShokoOver(tmp, _ => new ReconcileRules());
        File.WriteAllText(visible, LegacyFile);
        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);

        var backup = File.ReadAllText(tmp.File("plex-reconciler.legacy-rules.json"));
        Assert.DoesNotContain("PlexToken", backup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WebhookToken", backup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", backup, StringComparison.Ordinal);
        Assert.DoesNotContain("PlexUrl", backup, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["plex-reconciler.json", "plex-reconciler.legacy-rules.json"],
            Directory.GetFiles(tmp.Path, "plex-reconciler*").Select(Path.GetFileName).Order().ToArray());
    }

    [Fact]
    public void Setup_BacksUpOnlyTheLegacyKeysThatArePresent()
    {
        using var tmp = new TempDirectory();
        var (service, visible, _) = ShokoOver(tmp, _ => new ReconcileRules());
        File.WriteAllText(visible, """{ "PlexToken": "secret", "pathMap": [{ "PlexPrefix": "/a", "ShokoPrefix": "/b" }] }""");
        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);

        using var backup = JsonDocument.Parse(File.ReadAllText(tmp.File("plex-reconciler.legacy-rules.json")));
        Assert.Equal([nameof(ReconcileRules.PathMap)], backup.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public void New_RecoversTheRulesFromTheBackupSetupWrote()
    {
        using var tmp = new TempDirectory();
        var (service, visible, _) = ShokoOver(tmp, _ => new ReconcileRules());
        File.WriteAllText(visible, LegacyFile);
        using var provider = Container(service.Object, tmp.Path);
        new Plugin().Setup(provider);
        // Shoko re-saves the visible configuration without the three keys.
        File.WriteAllText(visible, """{ "PlexUrl": "http://plex:32400", "PlexToken": "secret" }""");

        var rules = ReconcileRules.New(service.Object, Mock.Of<IPluginManager>());

        Assert.Equal([4, 7], rules.PlexSections);
        Assert.Equal([new PathMapEntry("/data/anime", "/mnt/anime"), new PathMapEntry("", "")], rules.PathMap);
        Assert.Equal(R2bPolicy.Ignore, rules.R2bPolicy);
    }

    [Fact]
    public void Setup_DoesNotOverwriteAnExistingBackup()
    {
        using var tmp = new TempDirectory();
        var (service, visible, _) = ShokoOver(tmp, _ => new ReconcileRules());
        File.WriteAllText(visible, LegacyFile);
        var backup = tmp.File("plex-reconciler.legacy-rules.json");
        File.WriteAllText(backup, """{ "PlexSections": [9] }""");
        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);

        Assert.Equal("""{ "PlexSections": [9] }""", File.ReadAllText(backup));
    }

    [Fact]
    public void Setup_SkipsTheBackupWhenRulesAlreadyExist()
    {
        using var tmp = new TempDirectory();
        var (service, visible, rules) = ShokoOver(tmp, _ => new ReconcileRules());
        File.WriteAllText(visible, LegacyFile);
        File.WriteAllText(rules, """{ "PlexSections": [4] }""");
        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);

        Assert.False(File.Exists(tmp.File("plex-reconciler.legacy-rules.json")));
    }

    [Fact]
    public void Setup_SkipsTheBackupWhenTheVisibleConfigHasNoLegacyKeys()
    {
        using var tmp = new TempDirectory();
        var (service, visible, _) = ShokoOver(tmp, _ => new ReconcileRules());
        File.WriteAllText(visible, """{ "PlexUrl": "http://plex:32400" }""");
        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);

        Assert.False(File.Exists(tmp.File("plex-reconciler.legacy-rules.json")));
    }

    [Fact]
    public void New_ReadsTheBackupWhenTheVisibleConfigLostTheKeys()
    {
        var path = _tmp.File("plex-reconciler.json");
        File.WriteAllText(_tmp.File("plex-reconciler.legacy-rules.json"), LegacyFile);
        // Re-saved by Shoko after the move: the three keys are gone, except a library list chosen since.
        File.WriteAllText(path, """{ "PlexUrl": "http://plex:32400", "PlexSections": [9] }""");

        var rules = NewFrom(path);

        Assert.Equal([9], rules.PlexSections);
        Assert.Equal([new PathMapEntry("/data/anime", "/mnt/anime"), new PathMapEntry("", "")], rules.PathMap);
        Assert.Equal(R2bPolicy.Ignore, rules.R2bPolicy);
    }

    // The loss this guards against: the rules cannot be created at Setup, the visible configuration is then saved
    // (Shoko's form or the plugin's own Plex link), which drops the three keys, and only later do the rules load.
    [Fact]
    public void RulesThatFailToLoadAtSetupStillGetTheRc3ValuesAfterTheVisibleConfigIsSaved()
    {
        using var tmp = new TempDirectory();
        var loads = 0;
        var (service, visible, _) = ShokoOver(tmp, cs =>
            ++loads == 1 ? throw new IOException("disk full") : ReconcileRules.New(cs, Mock.Of<IPluginManager>()));
        File.WriteAllText(visible, LegacyFile);
        using var provider = Container(service.Object, tmp.Path);

        new Plugin().Setup(provider);
        File.WriteAllText(visible, """{ "PlexUrl": "http://plex:32400", "PlexToken": "secret" }""");
        var rules = provider.GetRequiredService<IReconcileSettings>().Rules;

        Assert.Equal(2, loads);
        Assert.Equal([4, 7], rules.PlexSections);
        Assert.Equal([new PathMapEntry("/data/anime", "/mnt/anime"), new PathMapEntry("", "")], rules.PathMap);
        Assert.Equal(R2bPolicy.Ignore, rules.R2bPolicy);
    }
}
