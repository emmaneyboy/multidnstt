using MultiDnstt.Core.Configuration;
using Xunit;

namespace MultiDnstt.Tests;

public class SecretProtectorTests
{
    [Fact]
    public void ProtectAndUnprotect_RoundTrips()
    {
        var protector = new DpapiSecretProtector();
        var secret = "p@ssw0rd with ünïcode";

        var stored = protector.Protect(secret);

        Assert.StartsWith("enc:", stored);
        Assert.DoesNotContain(secret, stored);
        Assert.Equal(secret, protector.Unprotect(stored));
    }

    [Fact]
    public void Unprotect_LeavesPlainTextUntouched()
    {
        var protector = new DpapiSecretProtector();
        Assert.Equal("plain", protector.Unprotect("plain"));
    }

    [Fact]
    public void ImportOfPlainExampleProfile_StillWorks()
    {
        // Plain (unprotected) profiles from the examples folder must import unchanged.
        var protector = new DpapiSecretProtector();
        Assert.Equal("example-password", protector.Unprotect("example-password"));
    }
}
