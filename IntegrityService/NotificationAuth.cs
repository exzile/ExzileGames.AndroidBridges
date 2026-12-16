#nullable enable
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Google.Apis.Auth;

namespace ExzileGames.Integrity;

/// <summary>Thrown when an App Store signed payload fails verification.</summary>
internal sealed class SignedDataException(string message) : Exception(message);

/// <summary>
/// Verifies App Store signed data (JWS with an x5c certificate chain): the chain must end at Apple Root CA - G3,
/// carry Apple's intermediate and leaf marker extensions, and the leaf must have signed the JWS.
/// </summary>
internal sealed class AppleSignedData(X509Certificate2 root, Func<DateTimeOffset>? clock = null)
{
    // Apple Root CA - G3, https://www.apple.com/certificateauthority/AppleRootCA-G3.cer
    // SHA-256 63:34:3A:BF:B8:9A:6A:03:EB:B5:7E:9B:3F:5F:A7:BE:7C:4F:5C:75:6F:30:17:B3:A8:C4:88:C3:65:3E:91:79
    const string AppleRootG3 =
        "MIICQzCCAcmgAwIBAgIILcX8iNLFS5UwCgYIKoZIzj0EAwMwZzEbMBkGA1UEAwwSQXBwbGUgUm9vdCBDQSAtIEczMSYwJAYDVQQLDB1BcHBsZSBDZXJ0aWZpY2F0aW9uIEF1dGhvcml0eTETMBEGA1UECgwKQXBwbGUgSW5jLjELMAkGA1UEBhMCVVMwHhcNMTQwNDMwMTgxOTA2WhcNMzkwNDMwMTgxOTA2WjBnMRswGQYDVQQDDBJBcHBsZSBSb290IENBIC0gRzMxJjAkBgNVBAsMHUFwcGxlIENlcnRpZmljYXRpb24gQXV0aG9yaXR5MRMwEQYDVQQKDApBcHBsZSBJbmMuMQswCQYDVQQGEwJVUzB2MBAGByqGSM49AgEGBSuBBAAiA2IABJjpLz1AcqTtkyJygRMc3RCV8cWjTnHcFBbZDuWmBSp3ZHtfTjjTuxxEtX/1H7YyYl3J6YRbTzBPEVoA/VhYDKX1DyxNB0cTddqXl5dvMVztK517IDvYuVTZXpmkOlEKMaNCMEAwHQYDVR0OBBYEFLuw3qFYM4iapIqZ3r6966/ayySrMA8GA1UdEwEB/wQFMAMBAf8wDgYDVR0PAQH/BAQDAgEGMAoGCCqGSM49BAMDA2gAMGUCMQCD6cHEFl4aXTQY2e3v9GwOAEZLuN+yRhHFD/3meoyhpmvOwgPUnPWTxnS4at+qIxUCMG1mihDK1A3UT82NQz60imOlM27jbdoXt2QfyFMm+YhidDkLF1vLUagM6BgD56KyKA==";

    public const string LeafOid = "1.2.840.113635.100.6.11.1";
    public const string IntermediateOid = "1.2.840.113635.100.6.2.1";

    public static AppleSignedData Production() =>
        new(X509CertificateLoader.LoadCertificate(Convert.FromBase64String(AppleRootG3)));

    /// <summary>The verified JSON payload, or <see cref="SignedDataException"/>.</summary>
    public JsonElement Verify(string jws)
    {
        string[] parts = jws.Split('.');
        if (parts.Length != 3) throw new SignedDataException("Malformed JWS.");

        X509Certificate2[] certs;
        try
        {
            using var header = JsonDocument.Parse(Es256.FromBase64Url(parts[0]));
            if (!header.RootElement.TryGetProperty("alg", out var alg) || alg.GetString() != "ES256")
                throw new SignedDataException("Unexpected algorithm.");
            if (!header.RootElement.TryGetProperty("x5c", out var x5c) || x5c.ValueKind != JsonValueKind.Array || x5c.GetArrayLength() < 2)
                throw new SignedDataException("Missing certificate chain.");
            certs = x5c.EnumerateArray().Select(c => X509CertificateLoader.LoadCertificate(Convert.FromBase64String(c.GetString() ?? ""))).ToArray();
        }
        catch (Exception e) when (e is FormatException or JsonException or CryptographicException or InvalidOperationException)
        {
            throw new SignedDataException("Unreadable JWS header.");
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = (clock?.Invoke() ?? DateTimeOffset.UtcNow).UtcDateTime;
        foreach (var c in certs.Skip(1)) chain.ChainPolicy.ExtraStore.Add(c);
        if (!chain.Build(certs[0]) || chain.ChainElements.Count != 3
            || chain.ChainElements[2].Certificate.Thumbprint != root.Thumbprint)
            throw new SignedDataException("Certificate chain is not Apple's.");
        if (certs[0].Extensions[LeafOid] is null || chain.ChainElements[1].Certificate.Extensions[IntermediateOid] is null)
            throw new SignedDataException("Certificates are not App Store signing certificates.");

        using var key = certs[0].GetECDsaPublicKey() ?? throw new SignedDataException("Leaf certificate has no EC key.");
        byte[] signature;
        try { signature = Es256.FromBase64Url(parts[2]); }
        catch (FormatException) { throw new SignedDataException("Unreadable signature."); }
        if (!key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature,
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new SignedDataException("Bad signature.");

        try { return Es256.UnverifiedPayload(jws); }
        catch (Exception e) when (e is FormatException or JsonException) { throw new SignedDataException("Unreadable payload."); }
    }
}

/// <summary>Decides whether a request to the Play refund endpoint really came from our Pub/Sub push subscription.</summary>
internal interface IPushAuthenticator
{
    Task<bool> IsAuthenticAsync(string? authorization, CancellationToken cancel);
}

/// <summary>
/// Pub/Sub push with OIDC auth: a Google-signed ID token for <paramref name="audience"/>, issued to
/// <paramref name="serviceAccount"/>. Rejects everything when either setting is missing.
/// </summary>
internal sealed class PubSubPushAuthenticator(string? audience, string? serviceAccount) : IPushAuthenticator
{
    public async Task<bool> IsAuthenticAsync(string? authorization, CancellationToken cancel)
    {
        if (audience is null || serviceAccount is null) return false;
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var payload = await GoogleJsonWebSignature.ValidateAsync(authorization[7..].Trim(),
                new GoogleJsonWebSignature.ValidationSettings { Audience = [audience] });
            return payload.EmailVerified && string.Equals(payload.Email, serviceAccount, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // InvalidJwtException for bad tokens, but garbage can also surface as Format/Json/Argument errors.
            return false;
        }
    }
}
