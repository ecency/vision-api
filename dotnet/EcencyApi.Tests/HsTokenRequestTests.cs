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
