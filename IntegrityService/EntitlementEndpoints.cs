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

internal sealed record RevokedReply([property: JsonPropertyName("revoked")] IReadOnlyList<string> Revoked);

internal sealed record MessageReply([property: JsonPropertyName("message")] string Message);

/// <summary>
/// Store receipt validation, server-clock trials and refund notifications, returning signed "pro" entitlement
/// tokens. Same contract as Vexio3D's Firebase functions: the app posts to {base}/android, {base}/apple and
/// {base}/startTrial, and the stores post refunds to {base}/googlePlayNotification and {base}/appStoreNotification.
/// </summary>
internal sealed class EntitlementHandlers(
    EntitlementOptions options, IEntitlementStore store, IPlayPurchases play, IAppleTransactions apple,
    ILogger logger, Func<DateTimeOffset>? clock = null, IPushAuthenticator? push = null, AppleSignedData? appleData = null)
{
    const long DayMs = 86_400_000;
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    readonly IPushAuthenticator pushAuth = push ?? new PubSubPushAuthenticator(options.RtdnAudience, options.RtdnServiceAccount);
    readonly AppleSignedData appleSigned = appleData ?? AppleSignedData.Production();

    // Refund/revocation notification types that end an entitlement (Play RTDN).
    const int SubscriptionRevoked = 12, OneTimeProductCanceled = 2;

    public async Task<IResult> Android(JsonElement body, string client, CancellationToken cancel)
    {
        string? token = Text(body, "purchaseToken"), product = Text(body, "productId");
        bool isSubscription = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("isSubscription", out var s) && s.ValueKind == JsonValueKind.True;
        if (token is null || product is null) return Reply(400, false, "Missing required fields.");
        try
        {
            if (!await store.ConsumeRateLimitAsync("android", client, now().ToUnixTimeMilliseconds())) return Reply(429, false, "Rate limit exceeded.");
            switch (await store.ReservePurchaseAsync("android", token, product))
            {
                case ReserveResult.Replay: return Reply(409, false, "Purchase token replay detected.");
                case ReserveResult.Revoked: return Reply(200, false, "Purchase was refunded.");
            }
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
            switch (await store.ReservePurchaseAsync("apple", transaction, product))
            {
                case ReserveResult.Replay: return Reply(409, false, "Transaction replay detected.");
                case ReserveResult.Revoked: return Reply(200, false, "Purchase was refunded.");
            }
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

    /// <summary>
    /// Refund lookups for games that deliver purchases themselves (currency, passes): the game sends the receipt ids
    /// it delivered (<see cref="EntitlementRecords.PurchaseId"/>, so the server never needs the raw tokens) and takes
    /// back whatever comes back revoked. Answers {revoked:[ids]}.
    /// </summary>
    public async Task<IResult> Revoked(JsonElement body, string client)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("ids", out var list) || list.ValueKind != JsonValueKind.Array)
            return Results.Json(new MessageReply("Missing ids."), statusCode: 400);
        var ids = list.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).ToList();
        if (ids.Count > MaxRevokedIds || ids.Any(id => id is null || !IsReceiptId(id)))
            return Results.Json(new MessageReply("Invalid ids."), statusCode: 400);
        try
        {
            if (!await store.ConsumeRateLimitAsync("revoked", client, now().ToUnixTimeMilliseconds()))
                return Results.Json(new MessageReply("Rate limit exceeded."), statusCode: 429);
            return Results.Json(new RevokedReply(await store.RevokedAsync(ids.Distinct().ToList()!)));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Revoked lookup error");
            return Results.Json(new MessageReply("Internal error."), statusCode: 503);
        }
    }

    public const int MaxRevokedIds = 100;

    static bool IsReceiptId(string id) => id.Length == 64 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>
    /// Play Real-time Developer Notifications by Pub/Sub push. Only requests carrying our push subscription's OIDC
    /// token count. Refunds (voided purchases), revoked subscriptions and cancelled one-time purchases revoke the
    /// receipt; every other notification (renewals, new purchases, tests) is acknowledged and ignored.
    /// </summary>
    public async Task<IResult> GooglePlayNotification(JsonElement body, string? authorization, CancellationToken cancel = default)
    {
        if (!await pushAuth.IsAuthenticAsync(authorization, cancel))
            return Results.Json(new MessageReply("Unauthorized."), statusCode: 401);
        string? data = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("message", out var message) ? Text(message, "data") : null;
        if (data is null) return Results.Json(new MessageReply("Missing Pub/Sub message data."), statusCode: 400);
        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(data)));
            var root = doc.RootElement;
            if (Text(root, "packageName") is { } package && package != options.Package) return Results.NoContent();
            string? revoke = null;
            if (root.TryGetProperty("voidedPurchaseNotification", out var voided))
                revoke = Text(voided, "purchaseToken");
            else if (root.TryGetProperty("subscriptionNotification", out var sub) && Type(sub) == SubscriptionRevoked)
                revoke = Text(sub, "purchaseToken");
            else if (root.TryGetProperty("oneTimeProductNotification", out var oneTime) && Type(oneTime) == OneTimeProductCanceled)
                revoke = Text(oneTime, "purchaseToken");
            if (revoke is not null)
            {
                await store.SetStatusAsync("android", revoke, "revoked");
                logger.LogInformation("Play purchase revoked by RTDN");
            }
            return Results.NoContent();
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            // Acknowledge it: Pub/Sub would otherwise redeliver an unreadable message forever.
            logger.LogError(e, "Google Play RTDN parse error; message acknowledged and dropped");
            return Results.NoContent();
        }

        static int? Type(JsonElement n) =>
            n.TryGetProperty("notificationType", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : null;
    }

    /// <summary>
    /// App Store Server Notifications v2. The payload and its transaction info must be signed by Apple's chain;
    /// REFUND and REVOKE revoke the receipt, REFUND_REVERSED restores it, anything else is acknowledged.
    /// </summary>
    public async Task<IResult> AppStoreNotification(JsonElement body)
    {
        string? signed = Text(body, "signedPayload");
        if (signed is null) return Results.Json(new MessageReply("Missing signedPayload."), statusCode: 400);
        try
        {
            var payload = appleSigned.Verify(signed);
            string? type = Text(payload, "notificationType");
            if (!payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return Results.NoContent();
            if (Text(data, "bundleId") is { } bundle && bundle != options.AppleBundleId) return Results.NoContent();
            string? status = type switch { "REFUND" or "REVOKE" => "revoked", "REFUND_REVERSED" => "active", _ => null };
            if (status is null || Text(data, "signedTransactionInfo") is not { } signedTransaction) return Results.NoContent();

            var transaction = appleSigned.Verify(signedTransaction);
            // The app validates by transactionId; record both ids so either lookup sees the change.
            foreach (string? id in new[] { Text(transaction, "transactionId"), Text(transaction, "originalTransactionId") }.Distinct())
                if (id is not null) await store.SetStatusAsync("apple", id, status);
            logger.LogInformation("App Store {Type} applied", type);
            return Results.NoContent();
        }
        catch (SignedDataException e)
        {
            logger.LogWarning("Rejected App Store notification: {Reason}", e.Message);
            return Results.Json(new MessageReply("Unverified notification."), statusCode: 401);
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
