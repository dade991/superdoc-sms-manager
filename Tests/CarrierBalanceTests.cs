using SuperDoc.Sms.Services;
using Xunit;

namespace SuperDoc.Sms.Tests;

public sealed class CarrierBalanceTests
{
    [Theory]
    [InlineData("*323#")]
    [InlineData("*310#")]
    [InlineData("*101#")]
    [InlineData("#123#")]
    [InlineData("*123*1#")]
    [InlineData("*#06#")]
    public void AcceptsWellFormedUssdCodes(string code)
        => Assert.True(CarrierBalance.IsPlausibleCode(code));

    [Theory]
    [InlineData("")]
    [InlineData("323")]
    [InlineData("*323")]
    [InlineData("323#")]
    [InlineData("*32A#")]
    [InlineData("*٣٢٣#")]
    [InlineData("*३२३#")]
    [InlineData("*32 3#")]
    [InlineData("*323#;")]
    [InlineData(" *323#more")]
    public void RejectsMalformedUssdCodes(string code)
        => Assert.False(CarrierBalance.IsPlausibleCode(code));

    [Theory]
    [InlineData("1", true)]
    [InlineData("1 2", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("à", false)]
    [InlineData("١", false)]
    [InlineData("line\nbreak", false)]
    public void ValidatesTextResponsesAgainstTheDefaultUssdPayload(string response, bool expected)
        => Assert.Equal(expected, CarrierUssd.IsSupportedResponse(response));

    [Fact]
    public void AcceptsTheMaximumDefaultUssdPayloadLength()
        => Assert.True(CarrierUssd.IsSupportedResponse(new string('a', 182)));

    [Fact]
    public void RejectsResponsesLongerThanTheDefaultUssdPayloadLimit()
        => Assert.False(CarrierUssd.IsSupportedResponse(new string('a', 183)));

    [Fact]
    public async Task RejectsInvalidDialStringBeforeAccessingTheModem()
    {
        var result = await CarrierUssd.ExecuteAsync("not-a-ussd-code");

        Assert.False(result.Succeeded);
        Assert.Contains("not a valid USSD code", result.Error);
    }

    [Fact]
    public async Task BalanceQueryRejectsInvalidCodeWithoutAccessingTheModem()
    {
        var result = await new CarrierBalance().QueryAsync("not-a-ussd-code");

        Assert.False(result.Succeeded);
        Assert.Contains("not a valid USSD code", result.Error);
    }

    [Fact]
    public void TrimsWhitespaceBeforeValidating()
        => Assert.True(CarrierBalance.IsPlausibleCode("  *323#  "));

    [Fact]
    public void RejectsCodesLongerThanTheSupportedLimit()
        => Assert.False(CarrierBalance.IsPlausibleCode("*" + new string('1', 24) + "#"));

    [Fact]
    public void NigerianCarrierDoesNotReceiveAnAssumedBalanceCode()
        => Assert.Equal(string.Empty, CarrierBalance.DefaultCodeForCountry("234"));

    [Fact]
    public void VietnameseDefaultRemainsUnchanged()
        => Assert.Equal("*101#", CarrierBalance.DefaultCodeForCountry("84"));
}
