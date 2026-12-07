using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Tests;

public class PathMatcherTests
{
    private static ShokoVideoEntry Sf(int fileId, params string[] paths) => new(fileId, null, EquatableArray<int>.Empty, false, paths);

    private static readonly PathMapEntry[] Map = [new("/plex/anime", "/shoko/anime")];

    [Fact]
    public void ExactMatchWithPrefixMap()
    {
        // Both files share the fallback key, so only the rewritten exact hit can pick one.
        var f = Sf(1, "/shoko/anime/A/Season 01/x.mkv");
        var other = Sf(2, "/elsewhere/A/Season 01/x.mkv");
        var m = new PathMatcher([f, other], Map);
        Assert.Equal(new Match(f, "/shoko/anime/A/Season 01/x.mkv"), m.Lookup("/plex/anime/A/Season 01/x.mkv"));
    }

    [Fact]
    public void ExactHitBeatsFallbackCollision()
    {
        ShokoVideoEntry a = Sf(1, "/r1/Season 01/x.mkv"), b = Sf(2, "/r2/Season 01/x.mkv");
        Assert.Equal(new Match(b, "/r2/Season 01/x.mkv"), new PathMatcher([a, b], [new("/p", "/r2")]).Lookup("/p/Season 01/x.mkv"));
    }

    [Fact]
    public void LongestPrefixWins()
    {
        ShokoVideoEntry longF = Sf(1, "/long/A/x.mkv"), shortF = Sf(2, "/short/anime/A/x.mkv");
        var m = new PathMatcher([longF, shortF], [new("/plex", "/short"), new("/plex/anime", "/long")]);
        Assert.Equal(new Match(longF, "/long/A/x.mkv"), m.Lookup("/plex/anime/A/x.mkv"));
    }

    [Fact]
    public void PrefixMatchesOnlyOnComponentBoundary()
    {
        ShokoVideoEntry literal = Sf(1, "/plex/animeX/a/x.mkv"), decoy = Sf(2, "/shoko/animeX/a/x.mkv");
        var m = new PathMatcher([literal, decoy], [new("/plex/anime", "/shoko/anime")]);
        Assert.Equal(new Match(literal, "/plex/animeX/a/x.mkv"), m.Lookup("/plex/animeX/a/x.mkv"));
    }

    [Fact]
    public void TrailingSlashesOnMapPrefixesAreIgnored()
    {
        var f = Sf(1, "/shoko/anime/A/x.mkv");
        var m = new PathMatcher([f], [new("/plex/anime/", "/shoko/anime/")]);
        Assert.Equal(new Match(f, "/shoko/anime/A/x.mkv"), m.Lookup("/plex/anime/A/x.mkv"));
    }

    [Fact]
    public void FallbackUniqueParentFilename()
    {
        var f = Sf(1, "/other/root/Season 01/X.mkv");
        Assert.Equal(new Match(f, null), new PathMatcher([f], Map).Lookup("/plex/anime/zzz/season 01/x.MKV"));
    }

    [Fact]
    public void FallbackCollisionReturnsAmbiguous()
    {
        ShokoVideoEntry a = Sf(5, "/r1/Season 01/x.mkv"), b = Sf(3, "/r2/Season 01/x.mkv");
        Assert.Equal(new Ambiguous(new[] { 3, 5 }), new PathMatcher([a, b], Map).Lookup("/nowhere/Season 01/x.mkv"));
    }

    [Fact]
    public void SameFileTwiceUnderKeyIsUnique()
    {
        var f = Sf(1, "/r1/Season 01/x.mkv", "/r2/Season 01/x.mkv");
        Assert.Equal(new Match(f, null), new PathMatcher([f], Map).Lookup("/nowhere/Season 01/x.mkv"));
    }

    [Fact]
    public void ExactMatchCaseSensitiveButFallbackRescues()
    {
        var f = Sf(1, "/shoko/anime/A/X.mkv");
        Assert.Equal(new Match(f, null), new PathMatcher([f], []).Lookup("/shoko/anime/A/x.mkv")); // via fallback
    }

    [Fact]
    public void NoMatchReturnsNull()
    {
        var f = Sf(1, "/r1/Season 01/x.mkv");
        Assert.Null(new PathMatcher([f], Map).Lookup("/plex/anime/Q/y.mkv"));
    }

    [Fact]
    public void DuplicateExactPathIsAmbiguous()
    {
        ShokoVideoEntry a = Sf(7, "/shoko/anime/A/x.mkv"), b = Sf(3, "/shoko/anime/A/x.mkv");
        Assert.Equal(new Ambiguous(new[] { 3, 7 }), new PathMatcher([a, b], []).Lookup("/shoko/anime/A/x.mkv"));
    }

    // --- Lookup() says whether a hit was exact (after PathMap) or the parent+filename fallback ---

    [Fact]
    public void LookupExactHitCarriesShokoPath()
    {
        var f = Sf(1, "/shoko/anime/A/Season 01/x.mkv");
        Assert.Equal(new Match(f, "/shoko/anime/A/Season 01/x.mkv"), new PathMatcher([f], Map).Lookup("/plex/anime/A/Season 01/x.mkv"));
    }

    [Fact]
    public void LookupFallbackHitHasNoPath()
    {
        var showA = Sf(1, "/shoko/anime/Show A/Season 01/01.mkv");
        Assert.Equal(new Match(showA, null), new PathMatcher([showA], Map).Lookup("/plex/anime/Show B/Season 01/01.mkv"));
    }

    [Fact]
    public void LookupNullAndAmbiguousUnchanged()
    {
        ShokoVideoEntry a = Sf(5, "/r1/Season 01/x.mkv"), b = Sf(3, "/r2/Season 01/x.mkv");
        var m = new PathMatcher([a, b], Map);
        Assert.Equal(new Ambiguous(new[] { 3, 5 }), m.Lookup("/nowhere/Season 01/x.mkv"));
        Assert.Null(m.Lookup("/nowhere/Season 02/y.mkv"));
    }
}
