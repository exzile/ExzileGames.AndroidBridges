#nullable enable
using Google.Cloud.Firestore;

namespace ExzileGames.Integrity;

/// <summary>
/// Purchase receipts, trials and per-client rate limits. The Firestore layout (collections, document ids,
/// field names) is the one Vexio3D's Firebase functions wrote, so both services can share one database while
/// installed apps move over.
/// </summary>
internal enum ReserveResult { Reserved, Replay, Revoked }

internal interface IEntitlementStore
{
    /// <summary>
    /// Claims a receipt for a product: Replay when the same token was already seen for another product, Revoked when
    /// a refund notification already revoked it (a refunded purchase never validates again).
    /// </summary>
    Task<ReserveResult> ReservePurchaseAsync(string platform, string tokenOrTransactionId, string productId);
    Task UpdatePurchaseAsync(string platform, string tokenOrTransactionId, string productId, string status);
    /// <summary>Sets a receipt's status without knowing its product (refund notifications may not carry one).</summary>
    Task SetStatusAsync(string platform, string tokenOrTransactionId, string status);
    /// <summary>Which of these receipt ids (<see cref="EntitlementRecords.PurchaseId"/>) a refund notification revoked.</summary>
    Task<IReadOnlyList<string>> RevokedAsync(IReadOnlyList<string> purchaseIds);
    /// <summary>Counts a request; false when the client is over the limit for this route.</summary>
    Task<bool> ConsumeRateLimitAsync(string route, string client, long nowMs);
    /// <summary>The trial's start time, recording <paramref name="nowMs"/> on the first call for this install.</summary>
    Task<long> StartTrialAsync(string trialId, string platform, long nowMs);
}

internal static class EntitlementRecords
{
    public const int RateLimitMax = 30;
    public const long RateLimitWindowMs = 60_000;

    public static string PurchaseId(string platform, string tokenOrTransactionId) => Es256.Sha256Hex($"{platform}:{tokenOrTransactionId}");
    public static string TrialId(string installId) => Es256.Sha256Hex($"trial:{installId}");
    public static string RateLimitId(string route, string client) => Es256.Sha256Hex($"{route}:{client}");
}

internal sealed class FirestoreEntitlementStore(FirestoreDb db) : IEntitlementStore
{
    public Task<ReserveResult> ReservePurchaseAsync(string platform, string tokenOrTransactionId, string productId)
    {
        var doc = db.Collection("purchaseReceipts").Document(EntitlementRecords.PurchaseId(platform, tokenOrTransactionId));
        return db.RunTransactionAsync(async tx =>
        {
            var snap = await tx.GetSnapshotAsync(doc);
            string? status = snap.Exists && snap.TryGetValue("status", out string s) ? s : null;
            if (status == "revoked") return ReserveResult.Revoked;
            if (snap.Exists && snap.TryGetValue("productId", out string existingProduct) && existingProduct != productId)
                return ReserveResult.Replay;
            status ??= "pending";
            object firstSeen = snap.Exists && snap.TryGetValue("firstSeenAt", out Timestamp first) ? first : FieldValue.ServerTimestamp;
            tx.Set(doc, new Dictionary<string, object>
            {
                ["platform"] = platform,
                ["productId"] = productId,
                ["status"] = status,
                ["firstSeenAt"] = firstSeen,
                ["lastSeenAt"] = FieldValue.ServerTimestamp,
            }, SetOptions.MergeAll);
            return ReserveResult.Reserved;
        });
    }

    public Task UpdatePurchaseAsync(string platform, string tokenOrTransactionId, string productId, string status) =>
        db.Collection("purchaseReceipts").Document(EntitlementRecords.PurchaseId(platform, tokenOrTransactionId)).SetAsync(new Dictionary<string, object>
        {
            ["platform"] = platform,
            ["productId"] = productId,
            ["status"] = status,
            ["updatedAt"] = FieldValue.ServerTimestamp,
        }, SetOptions.MergeAll);

    public Task SetStatusAsync(string platform, string tokenOrTransactionId, string status) =>
        db.Collection("purchaseReceipts").Document(EntitlementRecords.PurchaseId(platform, tokenOrTransactionId)).SetAsync(new Dictionary<string, object>
        {
            ["platform"] = platform,
            ["status"] = status,
            ["updatedAt"] = FieldValue.ServerTimestamp,
        }, SetOptions.MergeAll);

    public async Task<IReadOnlyList<string>> RevokedAsync(IReadOnlyList<string> purchaseIds)
    {
        if (purchaseIds.Count == 0) return [];
        var snaps = await db.GetAllSnapshotsAsync(purchaseIds.Select(id => db.Collection("purchaseReceipts").Document(id)));
        return snaps.Where(s => s.Exists && s.TryGetValue("status", out string status) && status == "revoked").Select(s => s.Id).ToList();
    }

    public Task<bool> ConsumeRateLimitAsync(string route, string client, long nowMs)
    {
        var doc = db.Collection("rateLimits").Document(EntitlementRecords.RateLimitId(route, client));
        return db.RunTransactionAsync(async tx =>
        {
            var snap = await tx.GetSnapshotAsync(doc);
            long resetAt = Number(snap, "resetAt");
            long count = nowMs > resetAt ? 0 : Number(snap, "count");
            if (count >= EntitlementRecords.RateLimitMax && nowMs <= resetAt) return false;
            tx.Set(doc, new Dictionary<string, object>
            {
                ["route"] = route,
                ["client"] = client,
                ["count"] = count + 1,
                ["resetAt"] = nowMs > resetAt ? nowMs + EntitlementRecords.RateLimitWindowMs : resetAt,
                ["updatedAt"] = FieldValue.ServerTimestamp,
            }, SetOptions.MergeAll);
            return true;
        });
    }

    public Task<long> StartTrialAsync(string trialId, string platform, long nowMs)
    {
        var doc = db.Collection("trials").Document(trialId);
        return db.RunTransactionAsync(async tx =>
        {
            var snap = await tx.GetSnapshotAsync(doc);
            if (snap.Exists && snap.ContainsField("startedAtMs")) return Number(snap, "startedAtMs");
            tx.Set(doc, new Dictionary<string, object>
            {
                ["platform"] = platform,
                ["startedAtMs"] = nowMs,
                ["startedAt"] = FieldValue.ServerTimestamp,
            }, SetOptions.MergeAll);
            return nowMs;
        });
    }

    // Node wrote JS numbers, which Firestore may hold as integers or doubles.
    static long Number(DocumentSnapshot snap, string field)
    {
        if (!snap.Exists || !snap.ContainsField(field)) return 0;
        object? value = snap.GetValue<object>(field);
        return value switch { long l => l, double d => (long)d, int i => i, _ => 0 };
    }
}
