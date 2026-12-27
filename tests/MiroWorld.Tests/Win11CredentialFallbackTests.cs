using System.Text.Json;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class Win11CredentialFallbackTests
{
    [Theory]
    [InlineData(@"DOMAIN\user", "DOMAIN", "user")]
    [InlineData(@"MicrosoftAccount\user@outlook.com", "MicrosoftAccount", "user@outlook.com")]
    [InlineData("user@outlook.com", "", "user@outlook.com")]
    [InlineData("dry", "", "dry")]
    public void SplitsQualifiedUserNamesWithoutBreakingUpns(string raw, string expectedDomain, string expectedUser)
    {
        Assert.True(WindowsCredentialPrompt.TrySplitUserName(raw, out var domain, out var user));
        Assert.Equal(expectedDomain, domain);
        Assert.Equal(expectedUser, user);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    [InlineData(-2, false)]
    [InlineData(-3, false)]
    [InlineData(-4, false)]
    [InlineData(-5, false)]
    public void DistinguishesLogonFailuresFromInformationalCodes(int code, bool isFailure)
    {
        Assert.Equal(isFailure, RdpChildSessionHost.IsLogonFailureCode(code));
    }

    [Fact]
    public void CredentialsAreRedactedAndReferencesAreClearedOnDispose()
    {
        using var credential = new EphemeralRdpCredential("DOMAIN", "user", "test-password");
        Assert.Equal("[Redacted]", credential.ToString());
        Assert.Equal("{}", JsonSerializer.Serialize(credential));

        credential.Dispose();
        Assert.Empty(credential.Domain);
        Assert.Empty(credential.UserName);
        Assert.Empty(credential.Password);
    }

    [Fact]
    public void WtsReportsCurrentSessionUser()
    {
        var wts = new WtsChildSessionService();
        Assert.True(wts.IsChildSessionLoggedOn(WtsChildSessionService.CurrentSessionId));
    }

    [Fact]
    public void WtsRejectsInvalidSessionId()
    {
        var wts = new WtsChildSessionService();
        Assert.False(wts.IsChildSessionLoggedOn(-1));
    }
}
