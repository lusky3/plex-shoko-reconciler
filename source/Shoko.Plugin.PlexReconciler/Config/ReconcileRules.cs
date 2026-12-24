using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Config;

/// <summary>
/// The settings Shoko's Web UI cannot draw (a list of ids, a list of rows, an enum). It is not an
/// <see cref="IVisibleConfiguration"/>, so Shoko keeps it in its own file and never lists it in the settings form;
/// only the plugin's own pages edit it.
/// </summary>
public class ReconcileRules : IPluginConfiguration, IConfigurationWithNewFactory<ReconcileRules>,
    IConfigurationWithCustomValidation<ReconcileRules>
{
    /// <summary>Plex library section ids that hold anime (each at least 1).</summary>
    [Display(Name = "Plex libraries", Description = "Ids of the Plex libraries that hold anime (each at least 1). Nothing runs until at least one is set.")]
    public List<int> PlexSections { get; set; } = [];

    /// <summary>Ordered (Plex prefix, Shoko prefix) pairs; the longest prefix on a path-component boundary wins.</summary>
    [Display(Name = "Path map", Description = "Only needed when Plex and Shoko see the same files under different folders. The longest matching prefix wins. A row with an empty prefix is ignored.")]
    public List<PathMapEntry> PathMap { get; set; } = [];

    /// <summary>Whether a re-watch of a newer release records its own AniDB watch date (rule R3).</summary>
    [Display(Name = "Re-watch of a newer release", Description = "Record: mark the newer file watched on AniDB with its own watch date. Ignore: change nothing and only list it in the report.")]
    public R2bPolicy R2bPolicy { get; set; } = R2bPolicy.Record;

    /// <summary>Other Plex accounts paired with the Shoko users their plays are saved for.</summary>
    [Display(Name = "Users", Description = "Other Plex accounts whose plays are saved as watched for their own Shoko user. The Plex owner needs no entry.")]
    public List<UserMapping> UserMappings { get; set; } = [];

    /// <summary>
    /// The libraries, of any type, that the library picker saved since films are synced. Nothing is written for a
    /// selected movie library that is not among them. <see cref="New"/> leaves it empty on purpose: a selection taken
    /// over from an older version was made before films were synced.
    /// </summary>
    [Display(Name = "Confirmed libraries", Description = "Ids of the libraries saved in the library picker since movies are synced. Nothing is written for a selected movie library that is not listed here.")]
    public List<int> ConfirmedSections { get; set; } = [];

    /// <summary>
    /// The <see cref="PlexReconcilerConfig.PlexUrl"/> the picker listed the libraries of when it saved
    /// <see cref="ConfirmedSections"/>. Library ids belong to one server, so they confirm nothing at another address.
    /// </summary>
    [Display(Name = "Confirmed Plex server", Description = "The Plex URL the confirmed libraries were saved for. Nothing is written for a movie library while the Plex URL differs from it.")]
    public string ConfirmedServer { get; set; } = "";

    /// <summary>
    /// Whether the picker confirmed this movie library at this Plex address, so that a run may write for its films. A
    /// TV library needs no confirmation. A file edited by hand can hold null for either value, which confirms nothing.
    /// </summary>
    /// <param name="plexUrl">The address the library ids are read from, compared exactly.</param>
    public bool Confirms(int section, string? plexUrl) =>
        !string.IsNullOrEmpty(ConfirmedServer)
        && string.Equals(ConfirmedServer, plexUrl, StringComparison.Ordinal)
        && ConfirmedSections?.Contains(section) == true;

    // How Shoko 6.0.0 reads a configuration that is not Newtonsoft-based (ShokoJsonSerializers): property names
    // as declared but matched ignoring case, enums by name.
    private static readonly JsonSerializerOptions LegacyJson = new()
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Shoko calls this when the rules have no file yet, which on an upgrade from 0.1.0-rc.3 means the three values
    /// still sit in the visible configuration's file. They are copied from there; Shoko then saves the result. A key
    /// the visible file no longer has (it was saved since) is taken from the backup <see cref="BackUpLegacyRules"/>
    /// made. Anything that cannot be read gives that value's default.
    /// </summary>
    public static ReconcileRules New(IConfigurationService configurationService, IPluginManager pluginManager)
    {
        var rules = new ReconcileRules();
        if (PathOf<PlexReconcilerConfig>(configurationService) is not { } path)
            return rules;
        using var visible = ParseObject(path);
        using var backup = ParseObject(BackupPathFor(path));

        JsonElement? Find(string name) => FindKey(visible, name) ?? FindKey(backup, name);
        if (Read<List<int>>(Find(nameof(PlexSections))) is { } sections)
            // Shoko refuses to save an id below 1, and the rc.3 checks never let one be stored.
            rules.PlexSections = [.. sections.Where(id => id >= PlexReconcilerConfig.MinSectionId)];
        if (Read<List<PathMapEntry>>(Find(nameof(PathMap))) is { } pathMap)
            rules.PathMap = pathMap;
        if (Read<R2bPolicy?>(Find(nameof(R2bPolicy))) is { } policy && Enum.IsDefined(policy))
            rules.R2bPolicy = policy;
        return rules;
    }

    private static readonly string[] LegacyKeys = [nameof(PlexSections), nameof(PathMap), nameof(R2bPolicy)];

    /// <summary>The file beside the visible configuration's that keeps its rc.3 rule keys (and nothing else).</summary>
    internal static string BackupPathFor(string visiblePath) =>
        Path.Join(Path.GetDirectoryName(visiblePath), Path.GetFileNameWithoutExtension(visiblePath) + ".legacy-rules.json");

    /// <summary>
    /// Before the first load of the rules: writes the rc.3 keys the visible configuration's file still holds to a
    /// file beside it, so they survive a save of the visible configuration (which drops them) even when the rules
    /// cannot be created yet. Only those keys are written, never the tokens the visible file also holds, because the
    /// backup is kept. Does nothing once the rules file exists, and never overwrites a backup. Failures are logged:
    /// this runs in Setup, which must not fail.
    /// </summary>
    public static void BackUpLegacyRules(IConfigurationService configurationService, ILogger? logger)
    {
        try
        {
            if (PathOf<ReconcileRules>(configurationService) is not { } rulesPath || File.Exists(rulesPath)
                || PathOf<PlexReconcilerConfig>(configurationService) is not { } visiblePath)
                return;
            var backupPath = BackupPathFor(visiblePath);
            if (File.Exists(backupPath))
                return;
            var tempPath = backupPath + ".tmp";
            using (var visible = ParseObject(visiblePath))
            {
                var found = LegacyKeys
                    .Select(name => (Name: name, Value: FindKey(visible, name)))
                    .Where(key => key.Value is not null)
                    .ToList();
                if (found.Count == 0)
                    return;

                // Only the three rule settings: the visible file also holds the Plex and webhook tokens, and this
                // backup is kept.
                using (var stream = File.Create(tempPath))
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    foreach (var (name, value) in found)
                    {
                        writer.WritePropertyName(name);
                        value!.Value.WriteTo(writer);
                    }

                    writer.WriteEndObject();
                }
            }

            File.Move(tempPath, backupPath, overwrite: false);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "The library, path map and re-watch settings could not be backed up");
        }
    }

    private static string? PathOf<TConfig>(IConfigurationService configurationService)
        where TConfig : class, IConfiguration, new()
    {
        try
        {
            return configurationService.GetConfigurationInfo<TConfig>()?.Path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The JSON object in the file, or <c>null</c> when it is missing, unreadable or not an object.</summary>
    private static JsonDocument? ParseObject(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var document = JsonDocument.Parse(
                File.ReadAllText(path),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document;
            document.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The value under <paramref name="name"/>, matched ignoring case as Shoko reads it; <c>null</c> when absent.</summary>
    private static JsonElement? FindKey(JsonDocument? document, string name)
    {
        if (document is null)
            return null;
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        return null;
    }

    /// <summary>The value as <typeparamref name="T"/>, or <c>null</c> when it is missing or unreadable.</summary>
    private static T? Read<T>(JsonElement? value)
    {
        if (value is not { } element)
            return default;
        try
        {
            return element.Deserialize<T>(LegacyJson);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return default;
        }
    }

    /// <summary>
    /// Shoko runs this when it loads the stored rules as well as when it saves them, so, as for
    /// <see cref="PlexReconcilerConfig.Validate"/>, it rejects only what was never accepted. A re-watch rule the
    /// enum does not define is one of those: the planner refuses it, so no run with it ever worked.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(
        ReconcileRules config, IConfigurationService configurationService, IPluginManager pluginManager)
    {
        var errors = new Dictionary<string, IReadOnlyList<string>>();
        if (config.PlexSections is { Count: > 0 } && config.PlexSections.Any(id => id < PlexReconcilerConfig.MinSectionId))
            errors[nameof(PlexSections)] = [$"Every Plex library id must be at least {PlexReconcilerConfig.MinSectionId}."];
        if (!Enum.IsDefined(config.R2bPolicy))
            errors[nameof(R2bPolicy)] = [$"The re-watch rule must be one of: {string.Join(", ", Enum.GetNames<R2bPolicy>())}."];
        if (config.UserMappings is { } pairs && UserMappingCheck.ProblemWithList(pairs) is { } problem)
            errors[nameof(UserMappings)] = [problem];
        return errors;
    }
}
