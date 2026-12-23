using EcencyApi.Handlers;
using Xunit;

namespace EcencyApi.Tests;

/// <summary>
/// The notifications handler builds an upstream path by interpolating four
/// caller-supplied body values: the account name, the filter, a paging cursor and a
/// limit. Body values are arbitrary strings, so the first two are checked and the others
/// escaped: anything structural would be re-parsed when the string becomes a Uri, and the
/// upstream call carries this service's credentials, so a redirected path is a real
/// problem. Same reasoning as PostTipsPathTests.
/// </summary>
public class NotificationsPathTests
{
    [Fact]
    public void RealRequestsAreUnchanged()
    {
        // Notification ids and integer limits are unreserved characters; escaping must
        // be a no-op for them or this would change every live request.
        Assert.Equal(
            "activities/good-karma",
            PrivateApi.NotificationsPath("good-karma", null, null, null, false));
        Assert.Equal(
            "follows/good-karma",
            PrivateApi.NotificationsPath("good-karma", "follows", null, null, false));
        Assert.Equal(
            "activities/user.name?since=f-179530372",
            PrivateApi.NotificationsPath("user.name", null, "f-179530372", null, false));
        Assert.Equal(
            "follows/good-karma?since=f-179530372&limit=50",
            PrivateApi.NotificationsPath("good-karma", "follows", "f-179530372", "50", false));
        Assert.Equal(
            "activities/good-karma?limit=50",
            PrivateApi.NotificationsPath("good-karma", null, null, "50", false));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("alice/b")]
    [InlineData("alice?x=1")]
    [InlineData("alice#f")]
    [InlineData("alice ")]
    [InlineData("alice%2Fb")]
    [InlineData("../alice")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    public void OnlyAnAccountNameIsAUser(string username)
    {
        Assert.Null(PrivateApi.NotificationsPath(username, null, null, null, false));
        Assert.Null(PrivateApi.NotificationsPath(username, "follows", null, null, true));
    }

    [Fact]
    public void ANameInAnotherCaseIsOneToo()
    {
        Assert.Equal("activities/Good-Karma", PrivateApi.NotificationsPath("Good-Karma", null, null, null, false));
    }

    [Theory]
    // What the site and the apps send.
    [InlineData("activities")]
    [InlineData("rvotes")]
    [InlineData("mentions")]
    [InlineData("nfavorites")]
    [InlineData("nbookmarks")]
    [InlineData("follows")]
    [InlineData("replies")]
    [InlineData("reblogs")]
    [InlineData("transfers")]
    [InlineData("delegations")]
    [InlineData("payouts")]
    [InlineData("scheduled_published")]
    [InlineData("account_updates")]
    [InlineData("weekly_earnings")]
    [InlineData("tags")]
    public void EachNotificationTypeIsAFilter(string filter)
    {
        Assert.Equal($"{filter}/alice", PrivateApi.NotificationsPath("alice", filter, null, null, false));
    }

    [Theory]
    [InlineData("other")]
    [InlineData("Follows")]
    [InlineData("follows ")]
    [InlineData("follows/b")]
    [InlineData("follows?x=1")]
    [InlineData("follows#f")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    public void NothingElseIsAFilter(string filter)
    {
        // Also for the reader's own account.
        Assert.Null(PrivateApi.NotificationsPath("alice", filter, null, null, false));
        Assert.Null(PrivateApi.NotificationsPath("alice", filter, null, null, true));
    }

    [Fact]
    public void QueryValuesCannotAddParameters()
    {
        // A cursor or limit carrying `&` would otherwise append parameters of its own.
        var path = PrivateApi.NotificationsPath("good-karma", null, "a&limit=999", null, false);
        Assert.Equal("activities/good-karma?since=a%26limit%3D999", path);

        var withLimit = PrivateApi.NotificationsPath("good-karma", null, null, "1&x=2", false);
        Assert.Equal("activities/good-karma?limit=1%26x%3D2", withLimit);
    }

    [Fact]
    public void LimitJoinsWithAmpersandOnlyWhenSinceIsPresent()
    {
        // Preserves the original branching: limit rides `&` when since is present and
        // `?` when it is not, so an existing client's paging URLs do not change shape.
        Assert.Equal(
            "activities/alice?since=s&limit=10",
            PrivateApi.NotificationsPath("alice", null, "s", "10", false));
        Assert.Equal(
            "activities/alice?limit=10",
            PrivateApi.NotificationsPath("alice", null, null, "10", false));
    }

    [Fact]
    public void FullScopeIsAppendedOnlyForASelfView()
    {
        // Omitting the flag is the SAFE direction: enotify defaults to chain-derived
        // activity only, so a cross-account view needs no parameter at all.
        Assert.Equal(
            "activities/good-karma",
            PrivateApi.NotificationsPath("good-karma", null, null, null, false));

        Assert.Equal(
            "activities/good-karma?scope=full",
            PrivateApi.NotificationsPath("good-karma", null, null, null, true));
    }

    [Fact]
    public void FullScopeJoinsCorrectlyWithExistingQueryValues()
    {
        Assert.Equal(
            "follows/good-karma?since=f-179530372&limit=50&scope=full",
            PrivateApi.NotificationsPath("good-karma", "follows", "f-179530372", "50", true));

        Assert.Equal(
            "activities/good-karma?limit=50&scope=full",
            PrivateApi.NotificationsPath("good-karma", null, null, "50", true));

        Assert.Equal(
            "activities/good-karma?since=s&scope=full",
            PrivateApi.NotificationsPath("good-karma", null, "s", null, true));
    }

    [Fact]
    public void ACallerCannotForgeTheScopeParameter()
    {
        // scope is decided by the handler from the validated code, never read from the
        // body. A value trying to smuggle its own parameter is escaped into a literal,
        // and the real one is appended last regardless.
        var path = PrivateApi.NotificationsPath("good-karma", null, "s&scope=full", null, false);

        Assert.Equal("activities/good-karma?since=s%26scope%3Dfull", path);
        Assert.DoesNotContain("&scope=full", path);
    }
}
