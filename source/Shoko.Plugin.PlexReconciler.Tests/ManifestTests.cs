using System.Text.Json;
using System.Xml.Linq;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class ManifestTests
{
    [Fact]
    public void ManifestIdMatchesPluginId()
    {
        var manifestPath = Path.Combine(FindSolutionDirectory(), "manifest.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));

        var id = document.RootElement.GetProperty("id").GetString();

        Assert.Equal(Plugin.PluginId, Guid.Parse(id!));
    }

    [Theory]
    [InlineData("thumbnail_url", "PluginThumbnail", "design/branding/thumbnail.svg")]
    [InlineData("icon_url", "PluginIcon", "design/branding/icon.svg")]
    public void ManifestImageUrlPointsAtTheEmbeddedBrandingFileOnMain(string field, string projectProperty, string repoPath)
    {
        var root = FindSolutionDirectory();
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "manifest.json")));

        Assert.True(document.RootElement.TryGetProperty(field, out var url), $"manifest.json has no {field}");
        Assert.Equal($"https://raw.githubusercontent.com/lusky3/plex-shoko-reconciler/main/{repoPath}", url.GetString());
        Assert.True(File.Exists(Path.Combine(root, repoPath)), $"{repoPath} is missing");

        // Read as XML and trimmed: whitespace around the value changes nothing about which image the build embeds.
        var project = XDocument.Load(Path.Combine(root, "source", "Shoko.Plugin.PlexReconciler", "Shoko.Plugin.PlexReconciler.csproj"));
        var property = Assert.Single(project.Descendants(projectProperty));
        Assert.Equal($"../../{repoPath}", property.Value.Trim());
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
