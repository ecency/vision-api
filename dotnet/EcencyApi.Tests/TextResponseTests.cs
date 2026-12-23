using System.Text.Json.Nodes;
using EcencyApi.Handlers;
using EcencyApi.Infrastructure;
using Xunit;
using static EcencyApi.Tests.CurationDeskTestSupport;

namespace EcencyApi.Tests;

/// <summary>Only the pages of Routes.Fallback are HTML. Every other text is plain text.</summary>
public class TextResponseTests
{
    private const string PlainText = "text/plain; charset=utf-8";

    [Fact]
    public async Task AMessageIsPlainText()
    {
        var ctx = Post("/x", "{}");
        await ctx.SendText(400, "a < b");
        Assert.Equal(PlainText, ctx.Response.ContentType);
        Assert.Equal("a < b", Body(ctx));
    }

    [Theory]
    [InlineData(null, "a < b", "a < b")]
    [InlineData("\"a < b\"", null, "a < b")]
    [InlineData("42", null, "42")]
    public async Task AnUpstreamAnswerThatIsNoObjectIsPlainText(string? json, string? rawText, string body)
    {
        var ctx = Post("/x", "{}");
        await Upstream.SendLikeExpress(ctx, 200, json == null ? null : JsonNode.Parse(json), rawText);
        Assert.Equal(PlainText, ctx.Response.ContentType);
        Assert.Equal(body, Body(ctx));
    }

    [Fact]
    public async Task AFailedHandlerAnswersInPlainText()
    {
        var ctx = Post("/x", "{}");
        await ServerErrors.Handle(ctx, () => throw new InvalidOperationException());
        Assert.Equal(500, ctx.Response.StatusCode);
        Assert.Equal(PlainText, ctx.Response.ContentType);
    }

    [Fact]
    public async Task ThePageOfAnUnknownRouteStaysHtml()
    {
        var ctx = Get("/x");
        await Routes.Fallback(ctx);
        Assert.StartsWith("text/html", ctx.Response.ContentType);
    }

    [Theory]
    [InlineData("{\"a\":\"<b>\"}")]
    [InlineData("[\"<b>\"]")]
    [InlineData("true")]
    public async Task AnUpstreamObjectArrayOrBooleanIsJson(string json)
    {
        var ctx = Post("/x", "{}");
        await Upstream.SendLikeExpress(ctx, 200, JsonNode.Parse(json), null);
        Assert.Equal("application/json; charset=utf-8", ctx.Response.ContentType);
    }

    [Fact]
    public async Task AJsonAnswerOfOurOwnIsJson()
    {
        var ctx = Post("/x", "{}");
        await ctx.SendJson(400, new JsonObject { ["error"] = "a < b" });
        Assert.Equal("application/json; charset=utf-8", ctx.Response.ContentType);
    }

    [Fact]
    public async Task AFailedUpstreamAnswersInPlainText()
    {
        var late = Post("/x", "{}");
        await Upstream.Pipe(Task.FromException<UpstreamResponse>(new UpstreamTimeoutException("u", new Exception())), late);
        Assert.Equal((504, PlainText, "Upstream Timeout"), (late.Response.StatusCode, late.Response.ContentType, Body(late)));

        var gone = Post("/x", "{}");
        await Upstream.Pipe(Task.FromException<UpstreamResponse>(new HttpRequestException()), gone);
        Assert.Equal((500, PlainText, "Server Error"), (gone.Response.StatusCode, gone.Response.ContentType, Body(gone)));
    }

    [Fact]
    public async Task AnUncheckedSessionAnswersInPlainText()
    {
        var ctx = Post("/x", "{}");
        await ServerErrors.Handle(ctx, () => throw new TokenCheckUnavailableException("x"));
        Assert.Equal((503, PlainText), (ctx.Response.StatusCode, ctx.Response.ContentType));
    }

    [Fact]
    public async Task TheNotFoundPageStaysHtmlAndEscapesThePath()
    {
        var ctx = Post("/<b>&'\"", "{}");
        await Routes.Fallback(ctx);
        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.StartsWith("text/html", ctx.Response.ContentType);
        Assert.Contains("<pre>Cannot POST /%3Cb%3E&amp;&#39;%22</pre>", Body(ctx));
    }
}
