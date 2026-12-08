using System.Xml.Linq;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Shoko loads each plugin in its own context but shares every assembly the server ships, and a copy the plugin ships
/// is never used. A plugin compiled against a newer Microsoft.Data.Sqlite than the server's fails with "Could not load
/// file or assembly 'Microsoft.Data.Sqlite, Version=10.0.15.0'". Such packages must be compile-only references.
/// </summary>
public sealed class PluginPackagingTests
{
    private static readonly string[] ServerShippedPrefixes =
    [
        "Microsoft.Data.Sqlite",
        "Microsoft.EntityFrameworkCore",
        "SQLitePCLRaw",
    ];

    [Fact]
    public void PackagesTheServerShipsAreCompileOnly()
    {
        var project = Path.Combine(FindSolutionDirectory(), "source", "Shoko.Plugin.PlexReconciler", "Shoko.Plugin.PlexReconciler.csproj");
        var references = XDocument.Load(project).Descendants("PackageReference")
            .Select(e => (Name: (string?)e.Attribute("Include") ?? "", Excluded: (string?)e.Attribute("ExcludeAssets") ?? ""))
            .Where(r => ServerShippedPrefixes.Any(prefix => r.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.NotEmpty(references);
        var shipped = references
            .Where(r => !r.Excluded.Split(';', StringSplitOptions.TrimEntries).Contains("runtime", StringComparer.OrdinalIgnoreCase))
            .Select(r => r.Name)
            .ToList();
        Assert.Empty(shipped);
    }

    private static string FindSolutionDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (directory.GetFiles("*.slnx").Length > 0)
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate the directory containing the .slnx file.");
    }
}
