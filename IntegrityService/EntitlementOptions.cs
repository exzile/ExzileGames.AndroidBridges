#nullable enable
using System.Text;

namespace ExzileGames.Integrity;

/// <summary>
/// Settings for the entitlement endpoints (store receipt validation, signed "pro" entitlement tokens and
/// server-clock trials). They are switched on per deployment by ENTITLEMENT_PACKAGE; the Play Integrity
/// endpoints work the same either way. Secrets arrive as environment variables from Secret Manager, holding
/// base64-encoded PEM like the Firebase functions this replaces.
/// </summary>
internal sealed record EntitlementOptions(
    string Package,
    string Issuer,
    string KeyId,
    int TokenTtlDays,
    int TrialDays,
    string? EntitlementPrivateKeyPem,
    string? AppleKeyId,
    string? AppleIssuerId,
    string? ApplePrivateKeyPem,
    string AppleBundleId,
    string? FirestoreProject,
    string? RtdnAudience = null,
    string? RtdnServiceAccount = null)
{
    public static EntitlementOptions? FromEnvironment() => From(Environment.GetEnvironmentVariable);

    public static EntitlementOptions? From(Func<string, string?> env)
    {
        string? package = Value(env, "ENTITLEMENT_PACKAGE");
        if (package is null) return null;
        return new EntitlementOptions(
            package,
            Value(env, "ENTITLEMENT_ISSUER") ?? "exzilegames-entitlements",
            Value(env, "ENTITLEMENT_KID") ?? "ent-1",
            int.TryParse(Value(env, "ENTITLEMENT_TTL_DAYS"), out int ttl) ? ttl : 7,
            int.TryParse(Value(env, "TRIAL_DURATION_DAYS"), out int trial) ? trial : 14,
            DecodePem(Value(env, "ENTITLEMENT_PRIVATE_KEY")),
            Value(env, "APPLE_KEY_ID"),
            Value(env, "APPLE_ISSUER_ID"),
            DecodePem(Value(env, "APPLE_PRIVATE_KEY")),
            Value(env, "APPLE_BUNDLE_ID") ?? package,
            Value(env, "ENTITLEMENT_FIRESTORE_PROJECT"),
            // Play refund notifications arrive by Pub/Sub push with an OIDC token for this audience and account.
            Value(env, "RTDN_PUSH_AUDIENCE"),
            Value(env, "RTDN_PUSH_SERVICE_ACCOUNT"));
    }

    public bool AppleConfigured => AppleKeyId is not null && AppleIssuerId is not null && ApplePrivateKeyPem is not null;

    static string? Value(Func<string, string?> env, string name) => env(name) is { Length: > 0 } v ? v.Trim() : null;

    // Secrets hold base64 of the PEM text (avoids newline trouble in env vars); a raw PEM is accepted too.
    static string? DecodePem(string? value) =>
        value is null ? null : value.Contains("-----BEGIN", StringComparison.Ordinal) ? value : Encoding.UTF8.GetString(Convert.FromBase64String(value));
}
