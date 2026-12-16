using Google.Apis.AndroidPublisher.v3;
using Google.Apis.AndroidPublisher.v3.Data;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Services;

namespace ExzileGames.Integrity;

internal static class PurchaseVerifier
{
    public static bool ValidRequest(PurchaseVerification request) =>
        request.Integrity?.Action == IntegrityRequest.Purchase && request.Product is { Length: >= 1 and <= 100 } &&
        request.Product.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
        request.PurchaseToken is { Length: >= 1 and <= 2048 } && !request.PurchaseToken.Any(char.IsWhiteSpace) &&
        (request.Account == null || request.Account is { Length: <= 64 } && !request.Account.Any(char.IsWhiteSpace)) &&
        request.Quantity is >= 1 and <= 999 && request.BoundToIntegrity;

    /// <summary>A one-time product: purchased by this account, the same quantity, not refunded and not yet consumed.</summary>
    public static bool Matches(ProductPurchaseV2 purchase, PurchaseVerification request) =>
        purchase.PurchaseStateContext?.PurchaseState == "PURCHASED" &&
        string.Equals(purchase.ObfuscatedExternalAccountId, request.Account, StringComparison.OrdinalIgnoreCase) &&
        purchase.ProductLineItem?.Any(item => item.ProductId == request.Product &&
            item.ProductOfferDetails?.ConsumptionState == "CONSUMPTION_STATE_YET_TO_BE_CONSUMED" &&
            item.ProductOfferDetails.Quantity == request.Quantity &&
            item.ProductOfferDetails.RefundableQuantity == request.Quantity) == true;

    /// <summary>A subscription (VIP pass): active or in its grace period, for this product and account.</summary>
    public static bool Matches(SubscriptionPurchaseV2 purchase, PurchaseVerification request) =>
        purchase.SubscriptionState is "SUBSCRIPTION_STATE_ACTIVE" or "SUBSCRIPTION_STATE_IN_GRACE_PERIOD" &&
        string.Equals(purchase.ExternalAccountIdentifiers?.ObfuscatedExternalAccountId, request.Account, StringComparison.OrdinalIgnoreCase) &&
        purchase.LineItems?.Any(item => item.ProductId == request.Product) == true;

    public static async Task<AndroidPublisherService> CreateClient()
    {
        var credential = await GoogleCredential.GetApplicationDefaultAsync();
        return new AndroidPublisherService(new BaseClientService.Initializer
        {
            ApplicationName = "ExzileGames Purchases",
            HttpClientInitializer = credential.CreateScoped(AndroidPublisherService.Scope.Androidpublisher)
        });
    }
}
