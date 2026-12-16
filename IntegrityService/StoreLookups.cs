#nullable enable
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Google;
using Google.Apis.AndroidPublisher.v3;

namespace ExzileGames.Integrity;

/// <summary>A store's answer: whether the purchase is in a granting state, or the HTTP status of a failed lookup.</summary>
internal readonly record struct StoreAnswer(bool Valid, int? FailedStatus = null);

internal interface IPlayPurchases
{
    Task<StoreAnswer> CheckAsync(string package, string productId, string purchaseToken, bool isSubscription, CancellationToken cancel);
}

internal interface IAppleTransactions
{
    Task<StoreAnswer> CheckAsync(string transactionId, CancellationToken cancel);
}

/// <summary>Google Play Developer API: a one-time product must be purchased (purchaseState 0); a subscription paid (paymentState 1).</summary>
internal sealed class PlayPurchases(Task<AndroidPublisherService> client) : IPlayPurchases
{
    public async Task<StoreAnswer> CheckAsync(string package, string productId, string purchaseToken, bool isSubscription, CancellationToken cancel)
    {
        var google = await client.WaitAsync(cancel);
        try
        {
            if (isSubscription)
            {
                var sub = await google.Purchases.Subscriptionsv2.Get(package, purchaseToken).ExecuteAsync(cancel);
                return new StoreAnswer(SubscriptionPaid(sub, productId, DateTimeOffset.UtcNow));
            }
            var product = await google.Purchases.Products.Get(package, productId, purchaseToken).ExecuteAsync(cancel);
            return new StoreAnswer(product.PurchaseState == 0);
        }
        catch (GoogleApiException e)
        {
            return new StoreAnswer(false, (int)e.HttpStatusCode);
        }
    }

    /// <summary>
    /// The v1 rule ("payment received") on the v2 API: active, or cancelled with paid time left, for this product.
    /// Grace periods and pending payments don't count, as before.
    /// </summary>
    public static bool SubscriptionPaid(Google.Apis.AndroidPublisher.v3.Data.SubscriptionPurchaseV2 sub, string productId, DateTimeOffset now) =>
        sub.SubscriptionState switch
        {
            "SUBSCRIPTION_STATE_ACTIVE" => true,
            "SUBSCRIPTION_STATE_CANCELED" => sub.LineItems?.Any(i => i.ProductId == productId &&
                i.ExpiryTimeDateTimeOffset is { } expiry && expiry > now) == true,
            _ => false,
        } && sub.LineItems?.Any(i => i.ProductId == productId) == true;
}

/// <summary>App Store Server API: production first, then sandbox for TestFlight; a returned signedTransactionInfo means a real transaction.</summary>
internal sealed class AppleTransactions(EntitlementOptions options, HttpClient http) : IAppleTransactions
{
    public const string ProductionUrl = "https://api.storekit.apple.com";
    public const string SandboxUrl = "https://api.storekit-sandbox.apple.com";

    public async Task<StoreAnswer> CheckAsync(string transactionId, CancellationToken cancel)
    {
        string jwt = ServerApiToken(options, DateTimeOffset.UtcNow);
        var first = await Get(ProductionUrl, transactionId, jwt, cancel);
        using var response = first.StatusCode == HttpStatusCode.NotFound
            ? Dispose(first, await Get(SandboxUrl, transactionId, jwt, cancel))
            : first;
        if (!response.IsSuccessStatusCode) return new StoreAnswer(false, (int)response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        return new StoreAnswer(doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("signedTransactionInfo", out var info) && info.ValueKind == JsonValueKind.String);
    }

    Task<HttpResponseMessage> Get(string baseUrl, string transactionId, string jwt, CancellationToken cancel)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/inApps/v1/transactions/{Uri.EscapeDataString(transactionId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return http.SendAsync(request, cancel);
    }

    static HttpResponseMessage Dispose(HttpResponseMessage first, HttpResponseMessage second) { first.Dispose(); return second; }

    /// <summary>The short-lived ES256 token the App Store Server API requires.</summary>
    public static string ServerApiToken(EntitlementOptions options, DateTimeOffset now)
    {
        long iat = now.ToUnixTimeSeconds();
        return Es256.Sign(
            new Dictionary<string, object> { ["alg"] = "ES256", ["kid"] = options.AppleKeyId!, ["typ"] = "JWT" },
            new Dictionary<string, object> { ["iss"] = options.AppleIssuerId!, ["iat"] = iat, ["exp"] = iat + 3600, ["aud"] = "appstoreconnect-v1", ["bid"] = options.AppleBundleId },
            options.ApplePrivateKeyPem!);
    }
}
