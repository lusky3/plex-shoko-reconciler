using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class OwnWritesTests
{
    private readonly OwnWrites<int> _writes = new();

    [Fact]
    public void OverlappingWritesOfOneKeyStayMarkedUntilTheLastOneEnds()
    {
        var first = _writes.Mark(1);
        var second = _writes.Mark(1);

        first.Dispose();
        Assert.True(_writes.Contains(1));
        Assert.False(_writes.Contains(2));

        second.Dispose();
        Assert.False(_writes.Contains(1));
    }

    [Fact]
    public void TheMarkGoesAwayWhenTheWriteThrows()
    {
        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var mark = _writes.Mark(1);
            Assert.True(_writes.Contains(1));
            throw new InvalidOperationException("boom");
        }));

        Assert.False(_writes.Contains(1));
    }
}
