using System.Text.Json.Nodes;
using EcencyApi.Handlers;
using EcencyApi.Infrastructure;
using Xunit;

namespace EcencyApi.Tests;

/// <summary>
/// A report names its reporter from the validated code only: the body's own
/// <c>reporter</c> is whatever the caller typed. A report without a valid code is
/// still passed on, as anonymous.
/// </summary>
[Collection("report")]
public class ReportHandlerTests : IDisposable
{
    private readonly List<(string Endpoint, HttpMethod Method, JsonNode? Payload)> _calls = new();

    public ReportHandlerTests()
    {
        // `code` "as:alice" validates as alice; anything else is invalid.
        PrivateApi.ReportValidateCode = body =>
        {
            var code = body.Str("code");
            return Task.FromResult(code != null && code.StartsWith("as:", StringComparison.Ordinal) ? code[3..] : null);
        };
        PrivateApi.ReportUpstream = (endpoint, method, payload) =>
        {
            _calls.Add((endpoint, method, payload?.DeepClone()));
            return Task.FromResult(CurationDeskTestSupport.JsonResponse(200, "{}"));
        };
    }

    public void Dispose()
    {
        PrivateApi.ReportValidateCode = PrivateApi.ValidateCode;
        PrivateApi.ReportUpstream = (endpoint, method, payload) =>
            ApiClient.ApiRequest(endpoint, method, null, payload);
    }

    private async Task<(int Status, string? Payload)> Report(string body)
    {
        var ctx = CurationDeskTestSupport.Post("/private-api/report", body);
        await PrivateApi.Report(ctx);
        return (ctx.Response.StatusCode, _calls.Count == 0 ? null : Assert.Single(_calls).Payload!.ToJsonString());
    }

    [Fact]
    public async Task ReporterComesFromTheCodeNotTheBody()
    {
        var (status, payload) = await Report(
            """{"code":"as:alice","reporter":"mallory","type":"post","author":"bob","permlink":"p"}""");

        Assert.Equal(200, status);
        Assert.Equal("""{"type":"post","author":"bob","permlink":"p","reporter":"alice"}""", payload);
        Assert.Equal("report", _calls[0].Endpoint);
        Assert.Equal(HttpMethod.Post, _calls[0].Method);
    }

    [Theory]
    [InlineData("""{"reporter":"mallory","type":"account","author":"bob"}""")]
    [InlineData("""{"code":"forged","reporter":"mallory","type":"account","author":"bob"}""")]
    public async Task WithoutAValidCodeTheReportIsAnonymous(string body)
    {
        var (status, payload) = await Report(body);

        Assert.Equal(200, status);
        Assert.Equal("""{"type":"account","author":"bob","reporter":"anonymous"}""", payload);
    }

    [Fact]
    public async Task WhenTheCodeCannotBeCheckedNothingIsSentAndTheClientMayRetry()
    {
        // ServerErrors turns this into a 503 with Retry-After, as on every route with a code.
        PrivateApi.ReportValidateCode = _ => throw new TokenCheckUnavailableException("nodes unreachable");

        await Assert.ThrowsAsync<TokenCheckUnavailableException>(
            () => Report("""{"code":"as:alice","type":"account","author":"bob"}"""));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task NotesAreNotForwarded()
    {
        var (_, payload) = await Report("""{"code":"as:alice","type":"account","author":"bob","notes":"hi"}""");

        Assert.Equal("""{"type":"account","author":"bob","reporter":"alice"}""", payload);
    }

    [Theory]
    [InlineData("""{"type":"post","author":"bob"}""")]
    [InlineData("""{"type":"other","author":"bob"}""")]
    [InlineData("""{"type":"account"}""")]
    public async Task AnIncompleteReportIsRefusedBeforeAnyCall(string body)
    {
        var (status, _) = await Report(body);

        Assert.Equal(400, status);
        Assert.Empty(_calls);
    }
}
