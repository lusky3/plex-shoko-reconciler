using System.Reflection;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Shoko reads a plugin's version from the assembly version, which has no place for a suffix such as <c>-rc.8</c>: its
/// fourth number is the pre-release number. Without it every release candidate is the same version to Shoko, so an
/// update is never offered and installing one over another keeps the old files.
/// </summary>
public sealed class PluginVersionTests
{
    [Fact]
    public void TheAssemblyVersionCarriesTheReleaseCandidateNumber()
    {
        var assembly = typeof(Plugin).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        var parts = version.Split("-rc.");

        // a pre-release named any other way would lose its number again
        Assert.DoesNotContain('-', parts[0]);
        var expected = Version.Parse($"{parts[0]}.{(parts.Length > 1 ? parts[1] : "0")}");
        Assert.Equal(expected, assembly.GetName().Version);
    }
}
