using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace AlUmmahNow.ToolsCore.Tenancy;

/// <summary>
/// Whose a token is, by aun-core's rule: every tenant it names must be the brand's. One that names none is Al Ummah Now's, as
/// all were before there were brands. Only for keeping brands apart on this computer: the servers check the signature.
/// </summary>
public static class BrandToken
{
    public static bool Belongs(string brandId, string token)
    {
        var named = Tenants(token);
        return named.Count == 0 ? brandId == ToolsBrand.DefaultId : named.All(t => t == brandId);
    }

    private static List<string> Tenants(string token)
    {
        var named = new List<string>();
        if (token.Split('.') is not [_, var payload, ..]) return named;
        try
        {
            using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(payload));
            Read(claims.RootElement);
            if (claims.RootElement.ValueKind == JsonValueKind.Object && claims.RootElement.TryGetProperty("properties", out var properties)) Read(properties);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or DecoderFallbackException)
        {
            // Not a JWT: it names none
        }
        return named;

        void Read(JsonElement from)
        {
            if (from.ValueKind != JsonValueKind.Object) return;
            foreach (var key in new[] { "tenant_id", "tenantId" })
                if (from.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null)
                    // One that is not text can be no brand's
                    named.Add(value.ValueKind == JsonValueKind.String ? value.GetString()! : "?");
        }
    }
}
