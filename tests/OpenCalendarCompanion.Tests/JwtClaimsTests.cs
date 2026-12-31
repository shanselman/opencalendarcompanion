using System.Text;
using System.Text.Json;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class JwtClaimsTests
{
    static string Jwt(object payload) => "header." + Base64Url(JsonSerializer.Serialize(payload)) + ".signature";

    static string Base64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void ReadsAudienceIssuerTenantAndExpiry()
    {
        var claims = JwtClaims.TryRead(Jwt(new { aud = "https://outlook.office.com", iss = "https://sts.windows.net/issuer/", tid = "tenant-a", exp = 1_893_456_000 }));

        Assert.NotNull(claims);
        Assert.Equal("https://outlook.office.com", claims!.Value.Audience);
        Assert.Equal("https://sts.windows.net/issuer/", claims.Value.Issuer);
        Assert.Equal("tenant-a", claims.Value.TenantId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_893_456_000), claims.Value.ExpiresUtc);
    }

    // aud is a list when a token is valid for more than one resource, and both spellings occur.
    [Fact]
    public void ReadsAnAudienceList()
    {
        var claims = JwtClaims.TryRead(Jwt(new { aud = new[] { "https://outlook.office.com", "00000002-0000-0ff1-ce00-000000000000" } }));

        Assert.Equal(2, claims!.Value.Audiences.Count);
        Assert.Contains("00000002-0000-0ff1-ce00-000000000000", claims.Value.Audiences);
        Assert.Contains("https://outlook.office.com", claims.Value.Audience);
    }

    [Fact]
    public void ReadsTheTokenWithOrWithoutItsBearerPrefix()
    {
        var jwt = Jwt(new { tid = "tenant-a" });

        Assert.Equal("tenant-a", JwtClaims.TryRead(jwt)!.Value.TenantId);
        Assert.Equal("tenant-a", JwtClaims.TryRead("Bearer " + jwt)!.Value.TenantId);
    }

    [Fact]
    public void ReadsWhicheverAccountNameTheTokenCarries()
    {
        Assert.Equal("a@example.com", JwtClaims.TryRead(Jwt(new { upn = "a@example.com", unique_name = "other" }))!.Value.AccountName);
        Assert.Equal("b@example.com", JwtClaims.TryRead(Jwt(new { preferred_username = "b@example.com" }))!.Value.AccountName);
        Assert.Null(JwtClaims.TryRead(Jwt(new { tid = "tenant-a" }))!.Value.AccountName);
    }

    [Theory]
    [InlineData("not a token at all")]
    [InlineData("")]
    [InlineData("abc.def")]                  // two parts, but the payload is not JSON
    [InlineData("eyJ0aWQidGVuYW50LWEifQ")]   // one part, no payload segment
    public void ReportsNothingItCannotDescribeAsNull(string bearer) => Assert.Null(JwtClaims.TryRead(bearer));

    [Fact]
    public void MissingClaimsAreNullRatherThanAnError()
    {
        var claims = JwtClaims.TryRead(Jwt(new { }));

        Assert.NotNull(claims);
        Assert.Null(claims!.Value.Audience);
        Assert.Null(claims.Value.TenantId);
        Assert.Null(claims.Value.ExpiresUtc);
        Assert.Empty(claims.Value.Audiences);
    }

    [Fact]
    public void ClaimsOfAnUnexpectedTypeAreIgnoredRatherThanThrownOn()
    {
        var claims = JwtClaims.TryRead(Jwt(new { tid = 12345, exp = "1893456000", aud = 7 }));

        Assert.NotNull(claims);
        Assert.Null(claims!.Value.TenantId);
        Assert.Null(claims.Value.ExpiresUtc);
        Assert.Null(claims.Value.Audience);
    }

    [Theory]
    [InlineData(null, null, true)]     // nothing known yet
    [InlineData(null, "tenant-a", true)]
    [InlineData("tenant-a", null, true)]   // unreadable claims are not evidence of another tenant
    [InlineData("tenant-a", "tenant-a", true)]
    [InlineData("Tenant-A", "tenant-a", true)] // tenant ids are compared without case
    [InlineData("tenant-a", "tenant-b", false)]
    public void ASessionIsPinnedToTheTenantItSignedInWith(string? pinned, string? candidate, bool expected) =>
        Assert.Equal(expected, OwaTokenProvider.SameTenant(pinned, candidate));
}
