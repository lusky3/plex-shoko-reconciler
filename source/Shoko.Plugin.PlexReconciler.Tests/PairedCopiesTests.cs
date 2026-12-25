using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PairedCopiesTests
{
    private const string Server = "http://plex:32400";

    private readonly PairedCopies _copies = new();

    private void Add(int key, string server = Server) => _copies.Add(new PairedCopy(
        server, key.ToString(System.Globalization.CultureInfo.InvariantCulture), 20, 600_000, 0, DateTimeOffset.UnixEpoch, Applied: true));

    [Fact]
    public void TheLastTenAreKeptNewestFirst()
    {
        for (var key = 1; key <= 12; key++)
            Add(key);

        Assert.Equal(["12", "11", "10", "9", "8", "7", "6", "5", "4", "3"], _copies.Latest(Server).Select(copy => copy.RatingKey));
    }

    // A rating key and an account id mean something else on another server.
    [Fact]
    public void CopiesFromAnotherServerAreNotAnswered()
    {
        Add(1);
        Add(2, "http://another:32400");

        Assert.Equal("1", Assert.Single(_copies.Latest(Server)).RatingKey);
    }

    [Fact]
    public async Task ItCanBeReadWhileCopiesAreAdded()
    {
        var adding = Task.Run(() => Parallel.For(0, 5_000, key => Add(key)), TestContext.Current.CancellationToken);
        while (!adding.IsCompleted)
            Assert.InRange(_copies.Latest(Server).Count, 0, PairedCopies.Kept);
        await adding;

        Assert.Equal(PairedCopies.Kept, _copies.Latest(Server).Count);
    }
}
