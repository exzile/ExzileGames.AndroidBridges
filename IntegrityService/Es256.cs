#nullable enable
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExzileGames.Integrity;

/// <summary>Compact ES256 JWS signing (P-256, IEEE P1363 signature) and the small JSON/hash helpers around it.</summary>
internal static class Es256
{
    public static string Sign(object header, object payload, string privateKeyPem)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        string input = Base64Url(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        byte[] signature = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return input + "." + Base64Url(signature);
    }

    public static bool Verify(string jws, string publicKeyPem)
    {
        string[] parts = jws.Split('.');
        if (parts.Length != 3) return false;
        using var key = ECDsa.Create();
        key.ImportFromPem(publicKeyPem);
        return key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>The JSON payload of a compact JWS, without checking its signature.</summary>
    public static JsonElement UnverifiedPayload(string jws)
    {
        string[] parts = jws.Split('.');
        if (parts.Length < 2 || parts[1].Length == 0) throw new FormatException("Malformed JWS payload.");
        using var doc = JsonDocument.Parse(FromBase64Url(parts[1]));
        return doc.RootElement.Clone();
    }

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string value)
    {
        string s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    /// <summary>Lowercase hex SHA-256, matching Node's createHash("sha256").digest("hex").</summary>
    public static string Sha256Hex(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>First string value found for <paramref name="key"/>, searching nested objects depth-first in document order.</summary>
    public static string? FindString(JsonElement element, string key)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (FindString(item, key) is { } inArray) return inArray;
            return null;
        }
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (element.TryGetProperty(key, out var direct) && direct.ValueKind == JsonValueKind.String) return direct.GetString();
        foreach (var property in element.EnumerateObject())
            if (FindString(property.Value, key) is { } found) return found;
        return null;
    }
}
