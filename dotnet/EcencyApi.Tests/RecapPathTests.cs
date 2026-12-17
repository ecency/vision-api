using EcencyApi.Handlers;
using EcencyApi.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace EcencyApi.Tests;

/// <summary>
/// The recap routes pass a caller-supplied account or community into the upstream
/// path, which is called with this service's credentials. Only names that are what
/// they claim to be may reach it; anything else answers 404 here.
/// </summary>
public class RecapPathTests
{
    [Theory]
    [InlineData("good-karma", "recap/2026/good-karma")]
    [InlineData("Good-Karma", "recap/2026/good-karma")]
    [InlineData("@good-karma", "recap/2026/good-karma")]
    [InlineData("user.name", "recap/2026/user.name")]
    public void AnAccountMapsToItsRecap(string account, string expected)
    {
        Assert.Equal(expected, PrivateApi.RecapAccountPath(2026, account));
    }

    [Theory]
    [InlineData("ab")]                     // too short
    [InlineData("abcdefghijklmnopq")]      // too long
    [InlineData("a/b-c")]                  // a slash would add a segment
    [InlineData("abc?x=1")]                // a query would truncate the path
    [InlineData(".abc")]
    [InlineData("abc.")]
    [InlineData("ab_cd")]
    [InlineData("good-karma\n")]
    [InlineData("@@good-karma")]          // only one leading @ is a prefix
    [InlineData("")]
    [InlineData(null)]
    public void AnythingElseIsNoAccount(string? account)
    {
        Assert.Null(PrivateApi.RecapAccountPath(2026, account));
    }

    [Theory]
    [InlineData("hive-139531", "recap/2026/community/hive-139531")]
    [InlineData("HIVE-139531", "recap/2026/community/hive-139531")]
    public void ACommunityMapsToItsRecap(string community, string expected)
    {
        Assert.Equal(expected, PrivateApi.RecapCommunityPath(2026, community));
    }

    [Theory]
    [InlineData("hive-")]
    [InlineData("hive-12a")]
    [InlineData("general")]
    [InlineData("hive-1/../x")]
    [InlineData("hive-12345678901")]
    [InlineData("hive-139531\n")]       // a trailing newline must not pass the end anchor
    [InlineData(null)]
    public void AnythingElseIsNoCommunity(string? community)
    {
        Assert.Null(PrivateApi.RecapCommunityPath(2026, community));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2015)]
    public void AYearBeforeHiveHasNoRecap(int year)
    {
        Assert.Null(PrivateApi.RecapAccountPath(year, "good-karma"));
        Assert.Null(PrivateApi.RecapCommunityPath(year, "hive-139531"));
        Assert.Equal("recap/2025/good-karma", PrivateApi.RecapAccountPath(2025, "good-karma"));
    }

    [Fact]
    public void BothRoutesAreRegistered()
    {
        var app = WebApplication.CreateBuilder().Build();
        Routes.Map(app);
        var patterns = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText).ToHashSet();
        Assert.Contains("/private-api/recap/{year}/{account}", patterns);
        Assert.Contains("/private-api/recap/{year}/community/{community}", patterns);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("99999999999")]   // overflows int
    [InlineData("2026.5")]
    public async Task AMalformedYearAnswersJson404(string year)
    {
        foreach (var handler in new Func<HttpContext, Task>[] { PrivateApi.RecapAccount, PrivateApi.RecapCommunityGet })
        {
            var ctx = new DefaultHttpContext();
            ctx.Response.Body = new MemoryStream();
            ctx.Request.RouteValues["year"] = year;
            ctx.Request.RouteValues["account"] = "good-karma";
            ctx.Request.RouteValues["community"] = "hive-139531";
            await handler(ctx);
            ctx.Response.Body.Position = 0;
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            Assert.Equal(404, ctx.Response.StatusCode);
            Assert.Contains("not_found", body);
        }
    }

    [Fact]
    public void ARecapIsCacheableForAnHour()
    {
        Assert.StartsWith("public, max-age=3600", CachePolicy.Recap);
    }
}
