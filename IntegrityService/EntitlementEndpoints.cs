#nullable enable
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ExzileGames.Integrity;

internal sealed record ValidationReply(
    [property: JsonPropertyName("valid")] bool Valid,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("entitlementToken"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntitlementToken = null);

internal sealed record TrialReply(
    [property: JsonPropertyName("valid")] bool Valid,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("trialExpiresAt")] string TrialExpiresAt,
    [property: JsonPropertyName("entitlementToken"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntitlementToken = null);

internal sealed record MessageReply([property: JsonPropertyName("message")] string Message);

/// <summary>
/// Store receipt validation, server-clock trials and refund notifications, returning signed "pro" entitlement
/// tokens. Same contract as Vexio3D's Firebase functions: the app posts to {base}/android, {base}/apple and
/// {base}/startTrial, and the stores post refunds to {base}/googlePlayNotification and {base}/appStoreNotification.
/// </summary>
internal sealed class EntitlementHandlers(
    EntitlementOptions options, IEntitlementStore store, IPlayPurchases play, IAppleTransactions apple,
    ILogger logger, Func<DateTimeOffset>? clock = null)
{
    const long DayMs = 86_400_000;
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    public async Task<IResult> Android(JsonElement body, string client, CancellationToken cancel)
    {
        string? token = Text(body, "purchaseToken"), product = Text(body, "productId");
        bool isSubscription = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("isSubscription", out var s) && s.ValueKind == JsonValueKind.True;
        if (token is null || product is null) return Reply(400, false, "Missing required fields.");
        try
        {
            if (!await store.ConsumeRateLimitAsync("android", client, now().ToUnixTimeMilliseconds())) return Reply(429, false, "Rate limit exceeded.");
            if (!await store.ReservePurchaseAsync("android", token, product)) return Reply(409, false, "Purchase token replay detected.");
            var answer = await play.CheckAsync(options.Package, product, token, isSubscription, cancel);
            if (answer.FailedStatus is int status)
            {
                logger.LogWarning("Google Play API error {Status}", status);
                return Reply(200, false, $"Play API returned {status}.");
            }
            await store.UpdatePurchaseAsync("android", token, product, answer.Valid ? "active" : "inactive");
            return Reply(200, answer.Valid, answer.Valid ? "OK" : "Purchase not in valid state.",
                answer.Valid ? PurchaseToken("android", token, product) : null);
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            logger.LogError(e, "Android validation error");
            return Reply(200, false, "Internal validation error.");
        }
    }

    public async Task<IResult> Apple(JsonElement body, string client, CancellationToken cancel)
    {
        string? transaction = Text(body, "transactionId"), product = Text(body, "productId");
        if (transaction is null || product is null) return Reply(400, false, "Missing required fields.");
        if (!options.AppleConfigured)
        {
            logger.LogError("Apple validation secrets not configured.");
            return Reply(200, false, "Validation not configured.");
        }
        try
        {
            if (!await store.ConsumeRateLimitAsync("apple", client, now().ToUnixTimeMilliseconds())) return Reply(429, false, "Rate limit exceeded.");
            if (!await store.ReservePurchaseAsync("apple", transaction, product)) return Reply(409, false, "Transaction replay detected.");
            var answer = await apple.CheckAsync(transaction, cancel);
            if (answer.FailedStatus is int status)
            {
                logger.LogWarning("App Store Server API error {Status}", status);
                return Reply(200, false, $"App Store API returned {status}.");
            }
            await store.UpdatePurchaseAsync("apple", transaction, product, answer.Valid ? "active" : "inactive");
            return Reply(200, answer.Valid, answer.Valid ? "OK" : "Transaction not found.",
                answer.Valid ? PurchaseToken("apple", transaction, product) : null);
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            logger.LogError(e, "Apple validation error");
            return Reply(200, false, "Internal validation error.");
        }
    }

    public async Task<IResult> StartTrial(JsonElement body, string client)
    {
        string? install = Text(body, "installId");
        if (install is null || install.Length < 8) return Reply(400, false, "Missing or invalid installId.");
        string platform = Text(body, "platform") ?? "unknown";
        try
        {
            long nowMs = now().ToUnixTimeMilliseconds();
            if (!await store.ConsumeRateLimitAsync("startTrial", client, nowMs)) return Reply(429, false, "Rate limit exceeded.");
            string id = EntitlementRecords.TrialId(install);
            long startedAtMs = await store.StartTrialAsync(id, platform, nowMs);
            long expiresAtMs = startedAtMs + options.TrialDays * DayMs;
            bool active = now().ToUnixTimeMilliseconds() < expiresAtMs;
            string? token = active ? Token(id, platform, "trial", "trial", expiresAtMs) : null;
            return Results.Json(new TrialReply(active, active ? "Trial active." : "Trial already used.", IsoTime(expiresAtMs), token));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Start trial error");
            return Reply(200, false, "Internal trial error.");
        }
    }

    public async Task<IResult> GooglePlayNotification(JsonElement body)
    {
        string? data = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("message", out var message) ? Text(message, "data") : null;
        if (data is null) return Results.Json(new MessageReply("Missing Pub/Sub message data."), statusCode: 400);
        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(data)));
            string? token = Es256.FindString(doc.RootElement, "purchaseToken");
            string? product = Es256.FindString(doc.RootElement, "subscriptionId") ?? Es256.FindString(doc.RootElement, "sku");
            if (token is not null && product is not null) await store.UpdatePurchaseAsync("android", token, product, "revoked");
            return Results.NoContent();
        }
        catch (Exception e)
        {
            logger.LogError(e, "Google Play RTDN parse error");
            return Results.Json(new MessageReply("Invalid notification."), statusCode: 400);
        }
    }

    public async Task<IResult> AppStoreNotification(JsonElement body)
    {
        string? signed = Text(body, "signedPayload");
        if (signed is null) return Results.Json(new MessageReply("Missing signedPayload."), statusCode: 400);
        try
        {
            var payload = Es256.UnverifiedPayload(signed);
            string? transaction = Es256.FindString(payload, "originalTransactionId") ?? Es256.FindString(payload, "transactionId");
            string? product = Es256.FindString(payload, "productId");
            if (transaction is not null && product is not null) await store.UpdatePurchaseAsync("apple", transaction, product, "revoked");
            return Results.NoContent();
        }
        catch (Exception e)
        {
            logger.LogError(e, "App Store notification parse error");
            return Results.Json(new MessageReply("Invalid notification."), statusCode: 400);
        }
    }

    string? PurchaseToken(string platform, string tokenOrTransactionId, string product) =>
        Token(EntitlementRecords.PurchaseId(platform, tokenOrTransactionId), platform, product, "purchase",
            now().ToUnixTimeMilliseconds() + options.TokenTtlDays * DayMs);

    /// <summary>A signed "pro" entitlement the app verifies with its bundled public key, or null when no signing key is configured.</summary>
    public string? Token(string subject, string platform, string product, string kind, long expiresAtMs)
    {
        if (options.EntitlementPrivateKeyPem is null) return null;
        long iat = now().ToUnixTimeSeconds();
        return Es256.Sign(
            new Dictionary<string, object> { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = options.KeyId },
            new Dictionary<string, object>
            {
                ["iss"] = options.Issuer, ["sub"] = subject, ["iat"] = iat, ["exp"] = expiresAtMs / 1000,
                ["platform"] = platform, ["productId"] = product, ["kind"] = kind, ["entitlement"] = "pro",
            },
            options.EntitlementPrivateKeyPem);
    }

    /// <summary>JavaScript's Date.toISOString format.</summary>
    public static string IsoTime(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>The caller's address as Cloud Run reports it (first X-Forwarded-For entry).</summary>
    public static string ClientOf(HttpContext context) =>
        context.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim() is { Length: > 0 } forwarded
            ? forwarded
            : context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    static IResult Reply(int status, bool valid, string message, string? token = null) =>
        Results.Json(new ValidationReply(valid, message, token), statusCode: status);

    // Like the JavaScript `if (!value)` checks: a missing, non-string or empty value counts as absent.
    static string? Text(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
