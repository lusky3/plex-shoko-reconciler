using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Plugin.PlexReconciler.Domain;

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

    /// <summary>Whether a re-watch of a newer release records its own AniDB watch date (rule R2b).</summary>
    [Display(Name = "Re-watch of a newer release", Description = "Record: mark the newer file watched on AniDB with its own watch date. Ignore: change nothing and only list it in the report.")]
    public R2bPolicy R2bPolicy { get; set; } = R2bPolicy.Record;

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
    /// still sit in the visible configuration's file. They are copied from there; Shoko then saves the result.
    /// Anything that cannot be read gives that value's default.
    /// </summary>
    public static ReconcileRules New(IConfigurationService configurationService, IPluginManager pluginManager)
    {
        string? path;
        try
        {
            path = configurationService.GetConfigurationInfo<PlexReconcilerConfig>()?.Path;
        }
        catch (Exception)
        {
            path = null;
        }

        return FromLegacyFile(path);
    }

    private static ReconcileRules FromLegacyFile(string? path)
    {
        var rules = new ReconcileRules();
        JsonDocument document;
        try
        {
            if (path is null || !File.Exists(path))
                return rules;
            document = JsonDocument.Parse(
                File.ReadAllText(path),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return rules;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return rules;
            if (Read<List<int>>(document.RootElement, nameof(PlexSections)) is { } sections)
                // Shoko refuses to save an id below 1, and the rc.3 checks never let one be stored.
                rules.PlexSections = [.. sections.Where(id => id >= PlexReconcilerConfig.MinSectionId)];
            if (Read<List<PathMapEntry>>(document.RootElement, nameof(PathMap)) is { } pathMap)
                rules.PathMap = pathMap;
            if (Read<R2bPolicy?>(document.RootElement, nameof(R2bPolicy)) is { } policy && Enum.IsDefined(policy))
                rules.R2bPolicy = policy;
        }

        return rules;
    }

    /// <summary>The value under <paramref name="name"/> (any case), or <c>null</c> when it is missing or unreadable.</summary>
    private static T? Read<T>(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                return property.Value.Deserialize<T>(LegacyJson);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
            {
                return default;
            }
        }

        return default;
    }

    /// <summary>
    /// Shoko runs this when it loads the stored rules as well as when it saves them, so, as for
    /// <see cref="PlexReconcilerConfig.Validate"/>, it rejects only what was never accepted.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(
        ReconcileRules config, IConfigurationService configurationService, IPluginManager pluginManager)
    {
        var errors = new Dictionary<string, IReadOnlyList<string>>();
        if (config.PlexSections is { Count: > 0 } && config.PlexSections.Any(id => id < PlexReconcilerConfig.MinSectionId))
            errors[nameof(PlexSections)] = [$"Every Plex library id must be at least {PlexReconcilerConfig.MinSectionId}."];
        return errors;
    }
}
