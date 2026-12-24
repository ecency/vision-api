using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using EcencyApi.Handlers;
using EcencyApi.Infrastructure;
using Xunit;

namespace EcencyApi.Tests;

/// <summary>
/// wallets-add hands the signup service everything it decides on, the wallet's proof
/// included, and passes a refusal back as it came so the client can show the reason.
/// </summary>
[Collection("listen")]
public class WalletsAddForwardTests : IDisposable
{
    private readonly HttpListener _upstream = new();
    private readonly Func<string> _authBefore = ApiClient.AuthSource;
    private readonly Func<string> _addrBefore = ApiClient.AddrSource;
    private readonly Func<IEnumerable<string?>, Task<JsonArray?>> _accountsBefore = PrivateApi.ValidationAccounts;
    private readonly Task<JsonNode?> _received;

    public WalletsAddForwardTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _upstream.Prefixes.Add($"http://127.0.0.1:{port}/");
        _upstream.Start();
        ApiClient.AddrSource = () => $"http://127.0.0.1:{port}";
        ApiClient.AuthSource = () => Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"User-Agent":"test"}"""));
        PrivateApi.ValidationAccounts = _ => Task.FromResult<JsonArray?>(new JsonArray()); // no such account yet
        _received = Receive();
    }

    public void Dispose()
    {
        ApiClient.AuthSource = _authBefore;
        ApiClient.AddrSource = _addrBefore;
        PrivateApi.ValidationAccounts = _accountsBefore;
        _upstream.Close();
    }

    private async Task<JsonNode?> Receive()
    {
        var ctx = await _upstream.GetContextAsync();
        var body = await new StreamReader(ctx.Request.InputStream, Encoding.UTF8).ReadToEndAsync();
        ctx.Response.StatusCode = 406;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("""{"code":1,"message":"the reason"}"""));
        ctx.Response.Close();
        return JsonNode.Parse(body);
    }

    [Fact]
    public async Task ForwardsTheProofAndTheReasonOfARefusal()
    {
        var ctx = CurationDeskTestSupport.Post("/private-api/wallets-add",
            """{"username":"alice","token":"SOL","address":"a1","meta":{"k":"v"},"proof":{"signature":"sig"},"other":1}""");
        await PrivateApi.WalletsAdd(ctx);

        var expected = JsonNode.Parse(
            """{"username":"alice","token":"SOL","address":"a1","meta":{"k":"v"},"proof":{"signature":"sig"},"logged_in":false}""");
        Assert.Equal(expected!.ToJsonString(), (await _received.WaitAsync(TimeSpan.FromSeconds(10)))!.ToJsonString());
        Assert.Equal(406, ctx.Response.StatusCode);
        Assert.Contains("the reason", CurationDeskTestSupport.Body(ctx));
    }

    [Theory]
    [InlineData("wallets/alice/./1")]
    [InlineData("wallets/alice/.#1")]
    [InlineData("wallets/alice/. ")]
    public async Task AnEndpointWithADotSegmentIsNotSent(string endpoint)
    {
        var answer = await ApiClient.ApiRequest(endpoint, HttpMethod.Delete);
        Assert.Equal(400, answer.Status);
        Assert.False(_received.IsCompleted);
    }

    [Fact]
    public async Task DotsInNamesAndQueriesAreFine()
    {
        await ApiClient.ApiRequest("wallets/a.lice/1..2?address=a.b", HttpMethod.Post, null, new JsonObject());
        Assert.NotNull(await _received.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
