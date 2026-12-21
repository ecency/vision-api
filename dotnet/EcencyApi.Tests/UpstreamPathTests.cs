using EcencyApi.Infrastructure;
using Xunit;

namespace EcencyApi.Tests;

/// <summary>An interpolated upstream endpoint keeps the shape it is written in.</summary>
public class UpstreamPathTests
{
    private static string? Of(UpstreamPath path) => path.Value;

    [Theory]
    [InlineData("good-karma")]
    [InlineData("a.b-c")]
    [InlineData("undefined")]
    [InlineData("@alice")]
    [InlineData("0b0e7a4e-1111-4222-8333-944445555666")]
    public void AnOrdinaryValueIsWrittenAsItIs(string value)
    {
        Assert.Equal($"things/{value}/parts?size=20&of={value}", Of($"things/{value}/parts?size=20&of={value}"));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a?b")]
    [InlineData("a#b")]
    [InlineData("a%2Fb")]
    [InlineData("a b")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a\nb")]
    [InlineData("")]
    [InlineData(null)]
    public void APathValueIsOneSegment(string? value) => Assert.Null(Of($"things/{value}"));

    [Theory]
    [InlineData("a&b=c")]
    [InlineData("a#b")]
    [InlineData("a\nb")]
    public void AQueryValueIsOneValue(string value) => Assert.Null(Of($"things?of={value}"));

    [Fact]
    public void OtherQueryValuesAndNumbersAreFine()
    {
        Assert.Equal("things?of=a/b c&n=5&none=", Of($"things?of={"a/b c"}&n={5}&none={(string?)null}"));
    }

    [Fact]
    public async Task ABadValueAnswers400WithoutARequest()
    {
        // Nothing is configured to send to, so sending would throw or time out.
        var value = "a/b";
        Assert.Equal(400, (await ApiClient.ApiRequest($"things/{value}", HttpMethod.Get)).Status);
    }
}
