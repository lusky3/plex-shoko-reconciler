using System.Text.Json;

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
