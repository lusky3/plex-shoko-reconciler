using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class UserMappingCheckTests
{
    private static readonly ShokoUserList Users = new(
        [new ShokoUserInfo(1, "owner", false), new ShokoUserInfo(2, "partner", false), new ShokoUserInfo(5, "anidb", true)],
        OwnerId: 1);

    [Theory]
    [InlineData(2, null)]
    [InlineData(9, "The Shoko user no longer exists.")]
    [InlineData(1, "The Shoko user is the one the Plex owner syncs with.")]
    [InlineData(5, "The Shoko user is Shoko's AniDB user.")]
    public void ProblemWithShokoUser_NamesWhyAPairCannotBeSynced(int shokoUserId, string? problem) =>
        Assert.Equal(problem, UserMappingCheck.ProblemWithShokoUser(new UserMapping(20, "partner", shokoUserId), Users));

    [Fact]
    public void ProblemWithShokoUser_SaysOwnerWhenTheOwnerIsAlsoTheAniDbUser()
    {
        var users = new ShokoUserList([new ShokoUserInfo(1, "owner", true)], OwnerId: 1);

        Assert.Equal(
            "The Shoko user is the one the Plex owner syncs with.",
            UserMappingCheck.ProblemWithShokoUser(new UserMapping(20, "partner", 1), users));
    }
}
