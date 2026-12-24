using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using EcencyApi.Handlers;
using EcencyApi.Infrastructure;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EcencyApi.Tests;

/// <summary>
/// wallets-add for an account that exists needs that account's login. A name with no
/// account yet is a sign-up: nobody could sign in for it, and its proof is the
/// service's to check.
/// </summary>
[Collection("session-token")]
public class WalletsAddLoginTests : IDisposable
{
    private readonly HttpListener _upstream = new();
    private readonly Func<string> _authBefore = ApiClient.AuthSource;
    private readonly Func<string> _addrBefore = ApiClient.AddrSource;
    private readonly List<string> _requests = new();
    private bool _rowStored;
    private int _rowStatus = 200;
    private int _chainReads;
    private JsonNode? _stored;

    public WalletsAddLoginTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _upstream.Prefixes.Add($"http://127.0.0.1:{port}/");
        _upstream.Start();
        ApiClient.AddrSource = () => $"http://127.0.0.1:{port}";
        ApiClient.AuthSource = () => Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"User-Agent":"test"}"""));
        PrivateApi.ResetHivesignerCache();
        Chain(name => TokenCheckUnavailableTests.Known(name));
        _ = Serve();
    }

    public void Dispose()
    {
        ApiClient.AuthSource = _authBefore;
        ApiClient.AddrSource = _addrBefore;
        PrivateApi.ValidationAccounts = names => HiveClients.Default.FindAccounts(names);
        PrivateApi.ResetHivesignerCache();
        _upstream.Close();
    }

    private void Chain(Func<string?, JsonArray?> answer) => PrivateApi.ValidationAccounts = names =>
    {
        _chainReads++;
        return Task.FromResult(answer(names.Single()));
    };

    private async Task Serve()
    {
        while (_upstream.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _upstream.GetContextAsync(); }
            catch { return; }
            var url = ctx.Request.Url!.PathAndQuery;
            lock (_requests) _requests.Add($"{ctx.Request.HttpMethod} {url}");
            if (url == "/wallet") _stored = JsonNode.Parse(await new StreamReader(ctx.Request.InputStream).ReadToEndAsync());
            var answer = url.StartsWith("/signup/exist-wallet-user", StringComparison.Ordinal)
                ? $$"""{"exist":{{(_rowStored ? "true" : "false")}}}"""
                : """{"wallets":[]}""";
            if (ctx.Request.HttpMethod == "GET") ctx.Response.StatusCode = _rowStatus;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer));
            ctx.Response.Close();
        }
    }

    private bool Stored
    {
        get { lock (_requests) return _requests.Contains("POST /wallet"); }
    }

    private static async Task<(int Status, string Body, string RetryAfter)> Add(JsonNode? username, string? code = null, JsonObject? extra = null)
    {
        var body = extra ?? new JsonObject();
        (body["username"], body["token"], body["address"]) = (username, "ETH", "0xabc");
        if (code != null) body["code"] = code;
        var ctx = CurationDeskTestSupport.Post("/private-api/wallets-add", body.ToJsonString());
        await ServerErrors.Handle(ctx, () => PrivateApi.WalletsAdd(ctx));
        return (ctx.Response.StatusCode, CurationDeskTestSupport.Body(ctx), ctx.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public async Task AnExistingAccountWithoutItsLoginIsRefused()
    {
        var answer = await Add("alice");

        // The sign-up page shows the message of the answer.
        Assert.Equal((401, """{"code":401,"message":"Log in to this account to add a wallet to it"}"""),
            (answer.Status, answer.Body));
        Assert.False(Stored);
    }

    [Fact]
    public async Task TheServiceIsToldWhetherTheAccountWasLoggedIn()
    {
        await Add("alice", TokenCheckUnavailableTests.Code(TokenCheckUnavailableTests.Key));
        Assert.True(_stored!["logged_in"]!.GetValue<bool>());

        Chain(_ => new JsonArray());
        await Add("newcomer", extra: new JsonObject { ["logged_in"] = true });
        Assert.False(_stored!["logged_in"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TheLoginOfAnotherAccountIsNotEnough()
    {
        // A good login of bob, and a code for alice that alice's key did not sign.
        Assert.Equal(401, (await Add("alice", TokenCheckUnavailableTests.Code(TokenCheckUnavailableTests.Key, "bob"))).Status);
        Assert.Equal(401, (await Add("alice", TokenCheckUnavailableTests.Code(TokenCheckUnavailableTests.OtherKey))).Status);
        Assert.False(Stored);
    }

    [Fact]
    public async Task TheAccountItselfLinksItsWallets()
    {
        Assert.Equal(200, (await Add("alice", TokenCheckUnavailableTests.Code(TokenCheckUnavailableTests.Key))).Status);
        Assert.True(Stored);
    }

    [Fact]
    public async Task ASignUpNeedsNoLogin()
    {
        // Nodes answer an unknown name with an empty list; one of null reads the same.
        foreach (var unknown in new[] { new JsonArray(), new JsonArray((JsonNode?)null) })
        {
            lock (_requests) _requests.Clear();
            Chain(_ => unknown);
            Assert.Equal(200, (await Add("newcomer")).Status);
            Assert.True(Stored);
        }
    }

    [Fact]
    public async Task ASignUpSentAgainAfterItsAccountAppearedStillReachesItsRow()
    {
        // The service answers from the stored row, it does not write over it.
        _rowStored = true;

        Assert.Equal(200, (await Add("alice")).Status);
        Assert.True(Stored);
    }

    [Fact]
    public async Task AChainThatCannotBeReadIsRetryableAndStoresNothing()
    {
        foreach (var code in new[] { null, TokenCheckUnavailableTests.Code(TokenCheckUnavailableTests.Key) })
        {
            Chain(_ => null);
            var answer = await Add("alice", code);
            Assert.Equal((503, ServerErrors.RetryAfterSeconds.ToString()), (answer.Status, answer.RetryAfter));
        }
        Assert.False(Stored);
    }

    [Fact]
    public async Task ARowThatCannotBeLookedUpIsRetryableAndStoresNothing()
    {
        _rowStored = true;
        _rowStatus = 500;
        Assert.Equal(503, (await Add("alice")).Status);

        ApiClient.AuthSource = () => ""; // no request can be made at all
        Assert.Equal(503, (await Add("alice")).Status);
        Assert.False(Stored);
    }

    [Fact]
    public async Task OnlyAnAccountNameIsPassedOn()
    {
        foreach (JsonNode? name in new JsonNode?[] { " alice", "alice\n", "alice\u001c", "Alice", "", null, 5, new JsonArray("alice") })
        {
            var answer = await Add(name);
            Assert.Equal((406, """{"code":16,"message":"Not a valid username"}"""), (answer.Status, answer.Body));
        }
        Assert.Equal(0, _chainReads);
        Assert.Empty(_requests);
    }
}
