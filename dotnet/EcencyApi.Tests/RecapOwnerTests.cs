using System.Text.Json.Nodes;
using EcencyApi.Handlers;
using EcencyApi.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;
using static EcencyApi.Tests.CurationDeskTestSupport;

namespace EcencyApi.Tests;

/// <summary>
/// The owner's recap routes: the account comes only from the signed code, the
/// backend call carries the internal service token, and nothing is cached.
/// They share the desk token seam, so they run in the desk collection.
/// </summary>
[Collection("curation-desk")]
public class RecapOwnerTests : IDisposable
{
    private readonly Recorder _upstream;

    public RecapOwnerTests()
    {
        _upstream = Install();
        PrivateApi.RecapUpstream = _upstream.Handle;
        PrivateApi.RecapValidateCode = PrivateApi.DeskValidateCode;  // "as:alice" -> alice
    }

    public void Dispose()
    {
        PrivateApi.RecapUpstream = (endpoint, method, headers, payload) =>
            ApiClient.ApiRequest(endpoint, method, headers, payload);
        PrivateApi.RecapValidateCode = PrivateApi.ValidateCode;
        Install();
    }

    private static async Task<HttpContext> Run(Func<HttpContext, Task> handler, string path, string body)
    {
        var ctx = Post(path, body);
        await handler(ctx);
        await Start(ctx);
        return ctx;
    }

    private static Task<HttpContext> Owner(string body) =>
        Run(PrivateApi.RecapOwner, "/private-api/recap/owner", body);

    private static Task<HttpContext> Visibility(string body) =>
        Run(PrivateApi.RecapVisibility, "/private-api/recap/visibility", body);

    [Fact]
    public async Task TheOwnerReadAsksForTheCodesAccount()
    {
        _upstream.Answer = _ => Task.FromResult(JsonResponse(200,
            "{\"meta\":{\"year\":2026},\"hidden\":false,\"recap\":{\"rewards\":{\"author_hp\":1}}}"));

        var ctx = await Owner("{\"code\":\"as:alice\",\"year\":2026,\"username\":\"bob\"}");

        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Contains("author_hp", Body(ctx));
        Assert.Equal("no-store", CacheControl(ctx));
        var call = Assert.Single(_upstream.Calls);
        Assert.Equal("recap-owner/2026/alice", call.Endpoint);
        Assert.Equal(HttpMethod.Get, call.Method);
        Assert.Equal(Token, call.Header(PrivateApi.DeskTokenHeader));
    }

    [Fact]
    public async Task TheOwnersNotFoundPassesThrough()
    {
        _upstream.Answer = _ => Task.FromResult(JsonResponse(404, "{\"reason\":\"not_eligible\"}"));

        var ctx = await Owner("{\"code\":\"as:alice\",\"year\":2026}");

        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.Contains("not_eligible", Body(ctx));
        Assert.Equal("no-store", CacheControl(ctx));
    }

    [Theory]
    [InlineData(true, "{\"hidden\":true}")]
    [InlineData(false, "{\"hidden\":false}")]
    public async Task VisibilitySendsOnlyTheFlag(bool hidden, string expected)
    {
        _upstream.Answer = _ => Task.FromResult(JsonResponse(200, expected));

        var ctx = await Visibility(
            $"{{\"code\":\"as:alice\",\"year\":2025,\"hidden\":{(hidden ? "true" : "false")},\"account\":\"bob\"}}");

        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal(expected, Body(ctx));
        Assert.Equal("no-store", CacheControl(ctx));
        var call = Assert.Single(_upstream.Calls);
        Assert.Equal("recap-owner/2025/alice/visibility", call.Endpoint);
        Assert.Equal(HttpMethod.Put, call.Method);
        Assert.Equal(Token, call.Header(PrivateApi.DeskTokenHeader));
        Assert.Equal(expected, call.Payload!.ToJsonString());
    }

    [Theory]
    [InlineData("{\"code\":\"as:alice\",\"year\":2026}")]
    [InlineData("{\"code\":\"as:alice\",\"year\":2026,\"hidden\":\"true\"}")]
    [InlineData("{\"code\":\"as:alice\",\"year\":2026,\"hidden\":1}")]
    [InlineData("{\"code\":\"as:alice\",\"year\":2026,\"hidden\":null}")]
    public async Task AFlagThatIsNotABooleanIs400(string body)
    {
        var ctx = await Visibility(body);

        Assert.Equal(400, ctx.Response.StatusCode);
        Assert.Empty(_upstream.Calls);
    }

    [Theory]
    [InlineData("{\"code\":\"as:alice\"}", 400)]
    [InlineData("{\"code\":\"as:alice\",\"year\":\"2026\"}", 400)]
    [InlineData("{\"code\":\"as:alice\",\"year\":2026.5}", 400)]
    [InlineData("{\"code\":\"as:alice\",\"year\":99999999999}", 400)]
    [InlineData("{\"code\":\"as:alice\",\"year\":2015}", 404)]
    public async Task ABadYearIsAnsweredHere(string body, int status)
    {
        foreach (var run in new Func<string, Task<HttpContext>>[]
                 { Owner, b => Visibility(b.Replace("}", ",\"hidden\":true}")) })
        {
            var ctx = await run(body);
            Assert.Equal(status, ctx.Response.StatusCode);
        }
        Assert.Empty(_upstream.Calls);
    }

    [Theory]
    [InlineData("{\"year\":2026,\"hidden\":true}")]
    [InlineData("{\"code\":\"nope\",\"year\":2026,\"hidden\":true}")]
    public async Task WithoutAValidCodeBothAre401(string body)
    {
        Assert.Equal(401, (await Owner(body)).Response.StatusCode);
        Assert.Equal(401, (await Visibility(body)).Response.StatusCode);
        Assert.Empty(_upstream.Calls);
    }

    [Fact]
    public async Task WithoutTheServiceTokenBothAre503BeforeValidating()
    {
        PrivateApi.DeskToken = null;
        var validations = 0;
        PrivateApi.RecapValidateCode = _ => { validations++; return Task.FromResult<string?>("alice"); };

        Assert.Equal(503, (await Owner("{\"code\":\"as:alice\",\"year\":2026}")).Response.StatusCode);
        Assert.Equal(503, (await Visibility("{\"code\":\"as:alice\",\"year\":2026,\"hidden\":true}")).Response.StatusCode);
        Assert.Equal(0, validations);
        Assert.Empty(_upstream.Calls);

        // a malformed body gets the same answer: the body is read only once configured
        Assert.Equal(503, (await Owner("{")).Response.StatusCode);
        Assert.Equal(503, (await Visibility("{")).Response.StatusCode);
    }

    [Fact]
    public void BothRoutesArePosts()
    {
        var app = WebApplication.CreateBuilder().Build();
        Routes.Map(app);
        var posts = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            .Select(e => e.RoutePattern.RawText).ToHashSet();
        Assert.Contains("/private-api/recap/owner", posts);
        Assert.Contains("/private-api/recap/visibility", posts);
    }
}
