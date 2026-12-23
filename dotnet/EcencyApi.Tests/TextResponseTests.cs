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
}
