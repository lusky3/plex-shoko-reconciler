using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PlexFileIndexTests
{
    private static readonly PathMapEntry[] Map = [new("/plex", "/shoko")];

    private static PlexItem Item(string key, params string[] paths) => new(key, 4, paths, 0, null);

    private static List<string> KeysAt(string shokoPath, params PlexItem[] items) =>
        [.. new PlexFileIndex(items, Map).ItemsAt(shokoPath).Select(item => item.RatingKey)];

    [Fact]
    public void EachItemIsFoundAtItsOwnPaths()
    {
        var items = new[] { Item("a", "/plex/a.mkv"), Item("b", "/plex/b1.mkv", "/plex/b2.mkv") };

        Assert.Equal(["a"], KeysAt("/shoko/a.mkv", items));
        Assert.Equal(["b"], KeysAt("/shoko/b1.mkv", items));
        Assert.Equal(["b"], KeysAt("/shoko/b2.mkv", items));
        Assert.Empty(KeysAt("/shoko/c.mkv", items));
    }

    [Fact]
    public void AFileWithTwoEpisodesHasTwoItems() =>
        Assert.Equal(["e1", "e2"], KeysAt("/shoko/e1-2.mkv", Item("e1", "/plex/e1-2.mkv"), Item("e2", "/plex/e1-2.mkv")));

    [Fact]
    public void AnItemIsListedOnceForAPathItHasTwice() =>
        Assert.Equal(["a"], KeysAt("/shoko/a.mkv", Item("a", "/plex/a.mkv", @"\plex\a.mkv"), Item("a", "/plex/a.mkv")));

    [Fact]
    public void ThePathMapIsApplied()
    {
        Assert.Empty(KeysAt("/plex/a.mkv", Item("a", "/plex/a.mkv")));
        Assert.Equal(["x"], KeysAt("/plexX/a.mkv", Item("x", "/plexX/a.mkv")));
    }

    [Theory]
    [InlineData(@"\plex\Show\a.mkv", "/shoko/Show/a.mkv")]
    [InlineData("/plex//Show/a.mkv", @"\shoko\Show\a.mkv")]
    [InlineData("/plex/Cafe\u0301/a.mkv", "/shoko/Caf\u00e9/a.mkv")]
    public void PathsAreComparedAsTheMatcherDoes(string plexPath, string shokoPath) =>
        Assert.Equal(["a"], KeysAt(shokoPath, Item("a", plexPath)));

    [Fact]
    public void TheFolderAndFileNameAloneAreNotEnough() =>
        Assert.Empty(KeysAt("/shoko/Show/a.mkv", Item("a", "/other/Show/a.mkv")));
}
