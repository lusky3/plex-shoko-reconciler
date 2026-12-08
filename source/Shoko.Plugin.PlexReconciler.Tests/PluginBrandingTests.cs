using System.Reflection;
using System.Text.Json;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Shoko's Installed plugins list shows the description and images it reads from the assembly metadata the build
/// stamps (<c>PackageOverview</c>, <c>PackageIcon</c>, <c>PackageThumbnail</c>). Without them the card is blank.
/// </summary>
public sealed class PluginBrandingTests
{
    private static readonly Assembly PluginAssembly = typeof(Plugin).Assembly;

    [Fact]
    public void TheOverviewIsStampedAndMatchesTheManifest()
    {
        var manifestPath = Path.Combine(FindSolutionDirectory(), "manifest.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var overview = document.RootElement.GetProperty("overview").GetString();

        Assert.False(string.IsNullOrWhiteSpace(overview));
        Assert.Equal(overview, Metadata("PackageOverview"));
    }

    [Theory]
    [InlineData("PackageIcon")]
    [InlineData("PackageThumbnail")]
    public void TheImageIsEmbeddedAsAnSvg(string key)
    {
        var resourceName = Metadata(key);
        Assert.False(string.IsNullOrEmpty(resourceName));
        Assert.StartsWith(PluginAssembly.GetName().Name + ".", resourceName, StringComparison.Ordinal);

        using var stream = PluginAssembly.GetManifestResourceStream(resourceName!);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        Assert.StartsWith("<svg", reader.ReadToEnd().TrimStart(), StringComparison.Ordinal);
    }

    private static string? Metadata(string key) =>
        PluginAssembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;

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
