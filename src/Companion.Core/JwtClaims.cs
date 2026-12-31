using System.Text;
using System.Text.Json;

namespace Companion;

// The handful of claims we read out of a bearer token before we are willing to reuse it.
//
// We read the payload and never check the signature. That is deliberate and it is also the limit of
// what this does: the token arrived from a Microsoft page that our WebView is pinned to, so we are not
// establishing that the token is genuine, only that it is the token we believe we are holding. Proving
// genuineness would mean validating the signature against the issuer's keys, which this does not do - so
// nothing that reads these claims should treat them as proof of who minted the token.
//
// Anything unreadable is reported as null rather than guessed at. Callers decide what to do with a
// token they cannot describe; they must not treat "could not read it" as "it looked fine".
public readonly struct JwtClaims
{
    public string? Audience { get; }

    // aud may be a single string or a list, and a list means the token is valid for several resources.
    public IReadOnlyList<string> Audiences { get; }

    public string? Issuer { get; }

    public string? TenantId { get; }

    public DateTimeOffset? ExpiresUtc { get; }

    // Usually an email address. Only for showing the user which account is which; never log it.
    public string? AccountName { get; }

    JwtClaims(string? audience, IReadOnlyList<string> audiences, string? issuer, string? tenantId, DateTimeOffset? expiresUtc, string? accountName)
    {
        Audience = audience;
        Audiences = audiences;
        Issuer = issuer;
        TenantId = tenantId;
        ExpiresUtc = expiresUtc;
        AccountName = accountName;
    }

    // Accepts the token with or without its "Bearer " prefix, because both reach us: the header value
    // we capture may carry either form.
    public static JwtClaims? TryRead(string bearer)
    {
        try
        {
            var space = bearer.IndexOf(' ');
            var jwt = space > 0 && bearer[..space].Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? bearer[(space + 1)..] : bearer;
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            using var doc = JsonDocument.Parse(Decode(parts[1]));
            var root = doc.RootElement;
            var audiences = ReadAudiences(root);
            return new JwtClaims(
                audiences.Count switch { 0 => null, 1 => audiences[0], _ => string.Join(" ", audiences) },
                audiences,
                Text(root, "iss"),
                Text(root, "tid"),
                root.TryGetProperty("exp", out var exp) && exp.ValueKind == JsonValueKind.Number && exp.TryGetInt64(out var seconds)
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null,
                Text(root, "upn") ?? Text(root, "preferred_username") ?? Text(root, "unique_name"));
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return null; // not a JWT, or not one we can describe
        }
    }

    static IReadOnlyList<string> ReadAudiences(JsonElement root)
    {
        if (!root.TryGetProperty("aud", out var aud)) return [];
        if (aud.ValueKind == JsonValueKind.String) return [aud.GetString() ?? ""];
        if (aud.ValueKind != JsonValueKind.Array) return [];
        return aud.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString() ?? "").ToList();
    }

    static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // base64url, padding optional, '-' and '_' instead of '+' and '/'.
    static string Decode(string base64Url)
    {
        var b64 = base64Url.Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
    }
}
