using System.Text.Json.Nodes;
using EcencyApi.Handlers;
using EcencyApi.Infrastructure;
using Xunit;

namespace EcencyApi.Tests;

/// <summary>
/// The HiveSigner code exchange put <c>code</c> and <c>client_secret</c> in the
/// token URL's query string, and a URL is what servers and proxies log by
/// default (#140). They travel in a JSON POST body instead, and the URL
/// carries nothing but the endpoint.
/// </summary>
public class HsTokenRequestTests
{
    private const string Code = "eyJzaWduZWRfbWVzc2FnZSI6eyJ0eXBlIjoicmVmcmVzaCJ9fQ.";
    private const string Secret = "s3cr+t&k=y/1";

    [Fact]
    public void UrlIsTheBareTokenEndpoint()
    {
        var r = AuthApi.HsTokenRequest(Code, Secret);

        Assert.Equal("https://hivesigner.com/api/oauth2/token", r.Url);
        Assert.DoesNotContain("?", r.Url);
        Assert.DoesNotContain("client_secret", r.Url);
        Assert.DoesNotContain(Code, r.Url);
    }

    [Fact]
    public void MethodIsPost()
    {
        Assert.Equal(HttpMethod.Post, AuthApi.HsTokenRequest(Code, Secret).Method);
    }

    [Theory]
    [InlineData(Code, Secret)]
    [InlineData("a+b/c=d&e", "x&y=z+/%20")]
    public void BodyCarriesCodeAndSecretVerbatim(string code, string secret)
    {
        var body = JsonNode.Parse(JsJson.Stringify(AuthApi.HsTokenRequest(code, secret).Payload))!;

        Assert.Equal(code, body["code"]!.GetValue<string>());
        Assert.Equal(secret, body["client_secret"]!.GetValue<string>());
        Assert.Equal(2, body.AsObject().Count);
    }
}

/// <summary>HsTokenRefresh sends exactly the request <see cref="AuthApi.HsTokenRequest"/> builds.</summary>
[Collection("hs-token")]
public class HsTokenRefreshHandlerTests : IDisposable
{
    private readonly List<(string Url, HttpMethod Method, JsonNode? Payload)> _sent = new();

    // A code that decodes to a JSON object, so the handler goes upstream.
    private static readonly string Code = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("""{"signed_message":{"type":"refresh","app":"ecency.app"},"authors":["alice"]}"""))
        .Replace('+', '-').Replace('/', '_').Replace('=', '.');

    public HsTokenRefreshHandlerTests()
    {
        AuthApi.HsTokenUpstream = (url, method, payload) =>
        {
            _sent.Add((url, method, payload?.DeepClone()));
            return Task.FromResult(CurationDeskTestSupport.JsonResponse(200, """{"access_token":"a"}"""));
        };
    }

    public void Dispose() => AuthApi.ResetHsTokenUpstream();

    [Fact]
    public async Task PostsTheCodeInTheBodyAndPassesTheAnswerThrough()
    {
        var ctx = CurationDeskTestSupport.Post("/auth-api/hs-token-refresh", JsJson.Stringify(new JsonObject { ["code"] = Code }));

        await AuthApi.HsTokenRefresh(ctx);

        var sent = Assert.Single(_sent);
        Assert.Equal("https://hivesigner.com/api/oauth2/token", sent.Url);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(Code, sent.Payload!["code"]!.GetValue<string>());
        // Not Assert.Equal: a failure would print the configured secret.
        Assert.True(
            sent.Payload!["client_secret"]!.GetValue<string>() == Config.HsClientSecret,
            "client_secret is not the configured secret");
        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal("""{"access_token":"a"}""", CurationDeskTestSupport.Body(ctx));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"code":"bm90LWEtdG9rZW4"}""")]
    public async Task AnUnusableCodeIs401WithoutAnUpstreamCall(string body)
    {
        var ctx = CurationDeskTestSupport.Post("/auth-api/hs-token-refresh", body);

        await AuthApi.HsTokenRefresh(ctx);

        Assert.Empty(_sent);
        Assert.Equal(401, ctx.Response.StatusCode);
    }
}

[CollectionDefinition("hs-token", DisableParallelization = true)]
public class HsTokenCollection { }

/// <summary>What the default sender actually puts on the wire, against a local listener.</summary>
public class HsTokenWireTests
{
    [Fact]
    public async Task SendsAJsonPostWithTheBodyAndNoQuery()
    {
        var (listener, url) = StartListener();
        using var _ = listener;

        string? method = null, contentType = null, query = null, body = null;
        var serve = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            method = ctx.Request.HttpMethod;
            contentType = ctx.Request.ContentType;
            query = ctx.Request.Url!.Query;
            using (var reader = new StreamReader(ctx.Request.InputStream)) body = await reader.ReadToEndAsync();
            var answer = System.Text.Encoding.UTF8.GetBytes("""{"access_token":"a"}""");
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(answer);
            ctx.Response.Close();
        });

        var token = AuthApi.HsTokenRequest("a+b/c=d&e", "x&y=z+/%20");
        var response = await AuthApi.DefaultHsTokenUpstream(url, token.Method, token.Payload);
        await serve.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("POST", method);
        Assert.Equal("application/json", contentType);
        Assert.Equal("", query);
        Assert.Equal("""{"code":"a+b/c=d&e","client_secret":"x&y=z+/%20"}""", body);
        Assert.Equal(200, response.Status);
    }

    [Fact]
    public async Task ARedirectIsNeverFollowed()
    {
        var (target, targetUrl) = StartListener();
        using var t = target;
        var hits = 0;
        _ = Task.Run(async () =>
        {
            while (target.IsListening)
            {
                try { var c = await target.GetContextAsync(); Interlocked.Increment(ref hits); c.Response.Close(); }
                catch { return; }
            }
        });

        var (origin, originUrl) = StartListener();
        using var o = origin;
        var serve = Task.Run(async () =>
        {
            var ctx = await origin.GetContextAsync();
            ctx.Response.StatusCode = 307;
            ctx.Response.RedirectLocation = targetUrl;
            ctx.Response.Close();
        });

        var token = AuthApi.HsTokenRequest("code", "secret");
        await Assert.ThrowsAsync<HttpRequestException>(
            () => AuthApi.DefaultHsTokenUpstream(originUrl, token.Method, token.Payload));
        await serve.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);

        Assert.Equal(0, Volatile.Read(ref hits));
    }

    // A free port can be taken between the probe and Start: retry on a fresh one.
    private static (System.Net.HttpListener Listener, string Url) StartListener()
    {
        for (var attempt = 0; ; attempt++)
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var listener = new System.Net.HttpListener();
            var url = $"http://127.0.0.1:{port}/api/oauth2/token/";
            listener.Prefixes.Add(url);
            try { listener.Start(); return (listener, url); }
            catch (System.Net.HttpListenerException) when (attempt < 4) { listener.Close(); }
        }
    }
}
