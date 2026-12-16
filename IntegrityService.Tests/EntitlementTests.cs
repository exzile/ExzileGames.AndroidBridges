using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ExzileGames.Integrity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ExzileGames.Integrity.Tests;

// The entitlement endpoints must answer exactly like Vexio3D's Firebase functions, because installed apps
// keep calling those while new builds call this service, and both share one Firestore database.
public class EntitlementTests
{
    sealed class MemoryStore : IEntitlementStore
    {
        public readonly Dictionary<string, (string Product, string Status)> Receipts = new();
        public readonly Dictionary<string, long> Trials = new();
        public int Calls;
        public bool Limited;
        public Task<ReserveResult> ReservePurchaseAsync(string platform, string id, string product)
        {
            string key = EntitlementRecords.PurchaseId(platform, id);
            if (Receipts.TryGetValue(key, out var r) && r.Status == "revoked") return Task.FromResult(ReserveResult.Revoked);
            if (Receipts.TryGetValue(key, out r) && r.Product is not null && r.Product != product) return Task.FromResult(ReserveResult.Replay);
            Receipts[key] = (product, Receipts.TryGetValue(key, out var e) ? e.Status : "pending");
            return Task.FromResult(ReserveResult.Reserved);
        }
        public Task UpdatePurchaseAsync(string platform, string id, string product, string status)
        {
            Receipts[EntitlementRecords.PurchaseId(platform, id)] = (product, status);
            return Task.CompletedTask;
        }
        public Task SetStatusAsync(string platform, string id, string status)
        {
            string key = EntitlementRecords.PurchaseId(platform, id);
            Receipts[key] = (Receipts.TryGetValue(key, out var e) ? e.Product : null!, status);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<string>> RevokedAsync(IReadOnlyList<string> ids) =>
            Task.FromResult<IReadOnlyList<string>>(ids.Where(id => Receipts.TryGetValue(id, out var r) && r.Status == "revoked").ToList());
        public string? Status(string platform, string id) =>
            Receipts.TryGetValue(EntitlementRecords.PurchaseId(platform, id), out var r) ? r.Status : null;
        public Task<bool> ConsumeRateLimitAsync(string route, string client, long nowMs) { Calls++; return Task.FromResult(!Limited); }
        public Task<long> StartTrialAsync(string trialId, string platform, long nowMs)
        {
            if (!Trials.ContainsKey(trialId)) Trials[trialId] = nowMs;
            return Task.FromResult(Trials[trialId]);
        }
    }

    sealed class FakePlay(StoreAnswer answer) : IPlayPurchases
    {
        public (string Package, string Product, string Token, bool Sub)? Last;
        public Task<StoreAnswer> CheckAsync(string package, string product, string token, bool sub, CancellationToken c)
        { Last = (package, product, token, sub); return Task.FromResult(answer); }
    }

    sealed class FakeApple(StoreAnswer answer) : IAppleTransactions
    {
        public Task<StoreAnswer> CheckAsync(string transactionId, CancellationToken c) => Task.FromResult(answer);
    }

    static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    static readonly string PrivatePem = Key.ExportPkcs8PrivateKeyPem();
    static readonly string PublicPem = Key.ExportSubjectPublicKeyInfoPem();
    static DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    static EntitlementOptions Options(bool apple = true) => EntitlementOptions.From(name => name switch
    {
        "ENTITLEMENT_PACKAGE" => "com.exzile.vexio3d",
        "ENTITLEMENT_ISSUER" => "vexio3d-validation",
        "ENTITLEMENT_PRIVATE_KEY" => Convert.ToBase64String(Encoding.UTF8.GetBytes(PrivatePem)),
        "APPLE_KEY_ID" => apple ? "ABCDE12345" : null,
        "APPLE_ISSUER_ID" => apple ? "00000000-0000-0000-0000-000000000000" : null,
        "APPLE_PRIVATE_KEY" => apple ? PrivatePem : null,
        _ => null,
    })!;

    sealed class FakePush : IPushAuthenticator
    {
        public Task<bool> IsAuthenticAsync(string? authorization, CancellationToken cancel) => Task.FromResult(authorization == "Bearer good");
    }

    // A stand-in for Apple's PKI: root -> intermediate (Apple's intermediate marker) -> leaf (App Store marker).
    sealed record TestPki(X509Certificate2 Root, X509Certificate2 Intermediate, X509Certificate2 Leaf, ECDsa LeafKey)
    {
        public static TestPki Create(bool markers = true)
        {
            var from = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
            var to = from.AddYears(10);
            var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var rootReq = new CertificateRequest("CN=Test Root", rootKey, HashAlgorithmName.SHA256);
            rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            var root = rootReq.CreateSelfSigned(from, to);

            var midKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var midReq = new CertificateRequest("CN=Test WWDR", midKey, HashAlgorithmName.SHA256);
            midReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            midReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            if (markers) midReq.CertificateExtensions.Add(new X509Extension(AppleSignedData.IntermediateOid, [0x05, 0x00], false));
            var mid = midReq.Create(root, from, to, [1]).CopyWithPrivateKey(midKey);

            var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var leafReq = new CertificateRequest("CN=Test Store Signing", leafKey, HashAlgorithmName.SHA256);
            leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            if (markers) leafReq.CertificateExtensions.Add(new X509Extension(AppleSignedData.LeafOid, [0x05, 0x00], false));
            var leaf = leafReq.Create(mid, from, to, [2]);
            return new TestPki(root, mid, leaf, leafKey);
        }

        public string Sign(string payloadJson)
        {
            var header = new Dictionary<string, object>
            {
                ["alg"] = "ES256",
                ["x5c"] = new[] { Leaf, Intermediate, Root }.Select(c => Convert.ToBase64String(c.RawData)).ToArray(),
            };
            using var payload = JsonDocument.Parse(payloadJson);
            return Es256.Sign(header, payload.RootElement, LeafKey.ExportPkcs8PrivateKeyPem());
        }
    }

    static readonly TestPki Pki = TestPki.Create();

    static EntitlementHandlers Handlers(MemoryStore store, IPlayPurchases? play = null, IAppleTransactions? apple = null, bool appleOn = true) =>
        new(Options(appleOn), store, play ?? new FakePlay(new(true)), apple ?? new FakeApple(new(true)), NullLogger.Instance, () => Now,
            new FakePush(), new AppleSignedData(Pki.Root, () => Now));

    static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    static (int Status, T Value) Read<T>(IResult result) =>
        (((IStatusCodeHttpResult)result).StatusCode ?? 200, ((IValueHttpResult<T>)result).Value!);

    static JsonElement Claims(string jws) => Es256.UnverifiedPayload(jws);

    [Fact]
    public void OnlyDeploymentsWithAPackageServeEntitlements() =>
        Assert.Null(EntitlementOptions.From(_ => null));

    [Fact]
    public async Task ValidProductPurchaseReturnsASignedProToken()
    {
        var store = new MemoryStore();
        var play = new FakePlay(new(true));
        var (status, reply) = Read<ValidationReply>(await Handlers(store, play).Android(
            Json("""{"purchaseToken":"tok-1","productId":"pro_lifetime","isSubscription":false}"""), "1.2.3.4", default));
        Assert.Equal(200, status);
        Assert.True(reply.Valid);
        Assert.Equal("OK", reply.Message);
        Assert.Equal(("com.exzile.vexio3d", "pro_lifetime", "tok-1", false), play.Last);
        Assert.True(Es256.Verify(reply.EntitlementToken!, PublicPem));
        var claims = Claims(reply.EntitlementToken!);
        Assert.Equal("vexio3d-validation", claims.GetProperty("iss").GetString());
        Assert.Equal(EntitlementRecords.PurchaseId("android", "tok-1"), claims.GetProperty("sub").GetString());
        Assert.Equal("pro", claims.GetProperty("entitlement").GetString());
        Assert.Equal("purchase", claims.GetProperty("kind").GetString());
        Assert.Equal("android", claims.GetProperty("platform").GetString());
        Assert.Equal(Now.AddDays(7).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
        Assert.Equal("active", store.Receipts[EntitlementRecords.PurchaseId("android", "tok-1")].Status);
        var header = JsonDocument.Parse(Es256.FromBase64Url(reply.EntitlementToken!.Split('.')[0])).RootElement;
        Assert.Equal("ES256", header.GetProperty("alg").GetString());
        Assert.Equal("ent-1", header.GetProperty("kid").GetString());
    }

    [Fact]
    public async Task InvalidAndFailedPurchasesGrantNothing()
    {
        var store = new MemoryStore();
        var (_, rejected) = Read<ValidationReply>(await Handlers(store, new FakePlay(new(false))).Android(
            Json("""{"purchaseToken":"t","productId":"p","isSubscription":true}"""), "c", default));
        Assert.False(rejected.Valid);
        Assert.Equal("Purchase not in valid state.", rejected.Message);
        Assert.Null(rejected.EntitlementToken);
        Assert.Equal("inactive", store.Receipts[EntitlementRecords.PurchaseId("android", "t")].Status);

        var (status, failed) = Read<ValidationReply>(await Handlers(new MemoryStore(), new FakePlay(new(false, 410))).Android(
            Json("""{"purchaseToken":"t","productId":"p"}"""), "c", default));
        Assert.Equal(200, status);
        Assert.Equal("Play API returned 410.", failed.Message);
    }

    [Fact]
    public async Task RejectsMissingFieldsReplaysAndBursts()
    {
        var store = new MemoryStore();
        var h = Handlers(store);
        Assert.Equal(400, Read<ValidationReply>(await h.Android(Json("""{"purchaseToken":"t"}"""), "c", default)).Status);
        Assert.Equal(400, Read<ValidationReply>(await h.Android(Json("""{"purchaseToken":"","productId":"p"}"""), "c", default)).Status);
        Assert.Equal(200, Read<ValidationReply>(await h.Android(Json("""{"purchaseToken":"t","productId":"p"}"""), "c", default)).Status);
        var (replay, reply) = Read<ValidationReply>(await h.Android(Json("""{"purchaseToken":"t","productId":"other"}"""), "c", default));
        Assert.Equal(409, replay);
        Assert.Equal("Purchase token replay detected.", reply.Message);
        store.Limited = true;
        Assert.Equal(429, Read<ValidationReply>(await h.Android(Json("""{"purchaseToken":"t","productId":"p"}"""), "c", default)).Status);
    }

    [Fact]
    public async Task AppleNeedsItsKeyAndReturnsATokenForRealTransactions()
    {
        var (_, off) = Read<ValidationReply>(await Handlers(new MemoryStore(), appleOn: false).Apple(
            Json("""{"transactionId":"2000","productId":"pro"}"""), "c", default));
        Assert.Equal("Validation not configured.", off.Message);

        var (_, ok) = Read<ValidationReply>(await Handlers(new MemoryStore()).Apple(
            Json("""{"transactionId":"2000","productId":"pro"}"""), "c", default));
        Assert.True(ok.Valid);
        Assert.Equal("apple", Claims(ok.EntitlementToken!).GetProperty("platform").GetString());

        var (_, missing) = Read<ValidationReply>(await Handlers(new MemoryStore(), apple: new FakeApple(new(false))).Apple(
            Json("""{"transactionId":"2000","productId":"pro"}"""), "c", default));
        Assert.Equal("Transaction not found.", missing.Message);
    }

    [Fact]
    public void AppStoreServerApiTokenIsWellFormed()
    {
        string jwt = AppleTransactions.ServerApiToken(Options(), Now);
        Assert.True(Es256.Verify(jwt, PublicPem));
        var claims = Claims(jwt);
        Assert.Equal("appstoreconnect-v1", claims.GetProperty("aud").GetString());
        Assert.Equal("com.exzile.vexio3d", claims.GetProperty("bid").GetString());
        Assert.Equal(3600, claims.GetProperty("exp").GetInt64() - claims.GetProperty("iat").GetInt64());
    }

    [Fact]
    public async Task TrialRunsOnTheServerClockAndCannotRestart()
    {
        var store = new MemoryStore();
        var h = Handlers(store);
        var body = Json("""{"installId":"0123456789abcdef","platform":"android"}""");
        var (_, first) = Read<TrialReply>(await h.StartTrial(body, "c"));
        Assert.True(first.Valid);
        Assert.Equal("Trial active.", first.Message);
        Assert.Equal(EntitlementHandlers.IsoTime(Now.AddDays(14).ToUnixTimeMilliseconds()), first.TrialExpiresAt);
        Assert.EndsWith(".000Z", first.TrialExpiresAt);
        Assert.Equal("trial", Claims(first.EntitlementToken!).GetProperty("kind").GetString());

        Now = Now.AddDays(3);
        var (_, again) = Read<TrialReply>(await h.StartTrial(body, "c"));
        Assert.Equal(first.TrialExpiresAt, again.TrialExpiresAt);

        Now = Now.AddDays(12);
        var (_, over) = Read<TrialReply>(await h.StartTrial(body, "c"));
        Assert.False(over.Valid);
        Assert.Equal("Trial already used.", over.Message);
        Assert.Null(over.EntitlementToken);
        Now = Now.AddDays(-15);

        Assert.Equal(400, Read<ValidationReply>(await h.StartTrial(Json("""{"installId":"short"}"""), "c")).Status);
    }

    static JsonElement Rtdn(string json) =>
        Json("{\"message\":{\"data\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)) + "\"}}");

    [Fact]
    public async Task PlayRefundRevokesTheReceiptAndItNeverValidatesAgain()
    {
        var store = new MemoryStore();
        var h = Handlers(store);
        var buy = Json("""{"purchaseToken":"tok-9","productId":"pro_lifetime","isSubscription":false}""");
        Assert.True(Read<ValidationReply>(await h.Android(buy, "c", default)).Value.Valid);

        // A voided-purchase (refund) notification carries no product id.
        Assert.IsType<NoContent>(await h.GooglePlayNotification(Rtdn(
            """{"packageName":"com.exzile.vexio3d","voidedPurchaseNotification":{"purchaseToken":"tok-9","orderId":"GPA.1","productType":2,"refundType":1}}"""), "Bearer good"));
        Assert.Equal("revoked", store.Status("android", "tok-9"));

        var (status, again) = Read<ValidationReply>(await h.Android(buy, "c", default));
        Assert.Equal(200, status);
        Assert.False(again.Valid);
        Assert.Equal("Purchase was refunded.", again.Message);
        Assert.Null(again.EntitlementToken);
        Assert.Equal("revoked", store.Status("android", "tok-9"));
    }

    [Fact]
    public async Task PlayNotificationsMustBeAuthenticAndOnlyRevocationsRevoke()
    {
        var store = new MemoryStore();
        var h = Handlers(store);
        var revoked = Rtdn("""{"packageName":"com.exzile.vexio3d","subscriptionNotification":{"notificationType":12,"purchaseToken":"tok-1","subscriptionId":"pro_monthly"}}""");

        Assert.Equal(401, Read<MessageReply>(await h.GooglePlayNotification(revoked, null)).Status);
        Assert.Equal(401, Read<MessageReply>(await h.GooglePlayNotification(revoked, "Bearer forged")).Status);
        Assert.Null(store.Status("android", "tok-1"));

        // Renewals and purchases must not revoke; neither must another app's notifications.
        await h.GooglePlayNotification(Rtdn("""{"packageName":"com.exzile.vexio3d","subscriptionNotification":{"notificationType":2,"purchaseToken":"tok-2","subscriptionId":"pro_monthly"}}"""), "Bearer good");
        await h.GooglePlayNotification(Rtdn("""{"packageName":"com.exzile.vexio3d","oneTimeProductNotification":{"notificationType":1,"purchaseToken":"tok-3","sku":"pro"}}"""), "Bearer good");
        await h.GooglePlayNotification(Rtdn("""{"packageName":"com.other.app","voidedPurchaseNotification":{"purchaseToken":"tok-4"}}"""), "Bearer good");
        await h.GooglePlayNotification(Rtdn("""{"version":"1.0","packageName":"com.exzile.vexio3d","testNotification":{"version":"1.0"}}"""), "Bearer good");
        Assert.Empty(store.Receipts);

        Assert.IsType<NoContent>(await h.GooglePlayNotification(revoked, "Bearer good"));
        Assert.Equal("revoked", store.Status("android", "tok-1"));
        Assert.Equal(400, Read<MessageReply>(await h.GooglePlayNotification(Json("{}"), "Bearer good")).Status);
        // Unreadable data is acknowledged (204) so Pub/Sub stops redelivering it.
        Assert.IsType<NoContent>(await h.GooglePlayNotification(Json("""{"message":{"data":"bm90IGpzb24="}}"""), "Bearer good"));
    }

    [Fact]
    public async Task GamesLookUpRefundedReceiptsByIdOnly()
    {
        var store = new MemoryStore();
        var h = Handlers(store);
        string Id(string token) => EntitlementRecords.PurchaseId("android", token);
        await h.GooglePlayNotification(Rtdn("""{"packageName":"com.exzile.vexio3d","voidedPurchaseNotification":{"purchaseToken":"gems-1"}}"""), "Bearer good");
        var ask = Json("{\"ids\":[\"" + Id("gems-1") + "\",\"" + Id("gems-2") + "\"]}");
        var (status, reply) = Read<RevokedReply>(await h.Revoked(ask, "c"));
        Assert.Equal(200, status);
        Assert.Equal([Id("gems-1")], reply.Revoked);
        // Raw tokens, other shapes and oversized batches are refused.
        Assert.Equal(400, Read<MessageReply>(await h.Revoked(Json("""{"ids":["gems-1"]}"""), "c")).Status);
        Assert.Equal(400, Read<MessageReply>(await h.Revoked(Json("{}"), "c")).Status);
        var many = Json("{\"ids\":[" + string.Join(",", Enumerable.Repeat("\"" + Id("x") + "\"", EntitlementHandlers.MaxRevokedIds + 1)) + "]}");
        Assert.Equal(400, Read<MessageReply>(await h.Revoked(many, "c")).Status);
        store.Limited = true;
        Assert.Equal(429, Read<MessageReply>(await h.Revoked(ask, "c")).Status);
    }

    [Fact]
    public async Task UnconfiguredPushAuthRejectsEverything() =>
        Assert.False(await new PubSubPushAuthenticator(null, null).IsAuthenticAsync("Bearer anything", default));

    [Theory]
    [InlineData(null)]
    [InlineData("Basic abc")]
    [InlineData("Bearer abc.def.ghi")]
    [InlineData("Bearer not-a-jwt")]
    public async Task GarbagePushTokensAreRejectedNotErrors(string? authorization) =>
        Assert.False(await new PubSubPushAuthenticator("https://x/googlePlayNotification", "rtdn-push@p.iam.gserviceaccount.com")
            .IsAuthenticAsync(authorization, default));

    static string AppleNotification(TestPki pki, string type, string transactionId, string bundle = "com.exzile.vexio3d") =>
        pki.Sign("{\"notificationType\":\"" + type + "\",\"data\":{\"bundleId\":\"" + bundle + "\",\"signedTransactionInfo\":\"" +
            pki.Sign("{\"transactionId\":\"" + transactionId + "\",\"originalTransactionId\":\"" + transactionId + "\",\"productId\":\"pro\"}") + "\"}}");

    [Fact]
    public async Task AppleRefundRevokesAndReversalRestores()
    {
        var store = new MemoryStore();
        var h = Handlers(store);
        var buy = Json("""{"transactionId":"1000","productId":"pro"}""");
        Assert.True(Read<ValidationReply>(await h.Apple(buy, "c", default)).Value.Valid);

        Assert.IsType<NoContent>(await h.AppStoreNotification(Json("{\"signedPayload\":\"" + AppleNotification(Pki, "REFUND", "1000") + "\"}")));
        Assert.Equal("revoked", store.Status("apple", "1000"));
        var refused = Read<ValidationReply>(await h.Apple(buy, "c", default)).Value;
        Assert.False(refused.Valid);
        Assert.Equal("Purchase was refunded.", refused.Message);

        Assert.IsType<NoContent>(await h.AppStoreNotification(Json("{\"signedPayload\":\"" + AppleNotification(Pki, "REFUND_REVERSED", "1000") + "\"}")));
        Assert.True(Read<ValidationReply>(await h.Apple(buy, "c", default)).Value.Valid);

        // Other notification types and other apps' notifications change nothing.
        await h.AppStoreNotification(Json("{\"signedPayload\":\"" + AppleNotification(Pki, "DID_RENEW", "1000") + "\"}"));
        await h.AppStoreNotification(Json("{\"signedPayload\":\"" + AppleNotification(Pki, "REFUND", "1000", "com.other.app") + "\"}"));
        Assert.Equal("active", store.Status("apple", "1000"));
    }

    [Fact]
    public async Task AppleNotificationsMustBeSignedByApplesChain()
    {
        var store = new MemoryStore();
        var h = Handlers(store);
        async Task<int> Post(string signed) => Read<MessageReply>(await h.AppStoreNotification(Json("{\"signedPayload\":\"" + signed + "\"}"))).Status;

        string genuine = AppleNotification(Pki, "REFUND", "2000");
        string[] parts = genuine.Split('.');
        string tampered = parts[0] + "." + Es256.Base64Url(Encoding.UTF8.GetBytes("""{"notificationType":"REFUND","data":{"signedTransactionInfo":"x"}}""")) + "." + parts[2];

        Assert.Equal(401, await Post(tampered));                                                  // payload changed after signing
        Assert.Equal(401, await Post(AppleNotification(TestPki.Create(), "REFUND", "2000")));     // someone else's root
        Assert.Equal(401, await Post(AppleNotification(TestPki.Create(markers: false), "REFUND", "2000")));
        Assert.Equal(401, await Post("e30.e30.sig"));                                             // no certificate chain
        Assert.Equal(401, await Post("bad"));
        Assert.Equal(400, Read<MessageReply>(await h.AppStoreNotification(Json("{}"))).Status);
        Assert.Empty(store.Receipts);
    }

    [Fact]
    public void ProductionTrustsAppleRootG3() =>
        Assert.NotNull(AppleSignedData.Production());

    [Theory] // The old v1 rule ("payment received") expressed on the v2 subscription states.
    [InlineData("SUBSCRIPTION_STATE_ACTIVE", "pro_monthly", 10, true)]
    [InlineData("SUBSCRIPTION_STATE_CANCELED", "pro_monthly", 10, true)]   // cancelled but paid time left
    [InlineData("SUBSCRIPTION_STATE_CANCELED", "pro_monthly", -1, false)]  // cancelled and expired
    [InlineData("SUBSCRIPTION_STATE_IN_GRACE_PERIOD", "pro_monthly", 10, false)]
    [InlineData("SUBSCRIPTION_STATE_ON_HOLD", "pro_monthly", 10, false)]
    [InlineData("SUBSCRIPTION_STATE_PENDING", "pro_monthly", 10, false)]
    [InlineData("SUBSCRIPTION_STATE_ACTIVE", "pro_yearly", 10, false)]     // token for a different product
    public void SubscriptionsCountOnlyWhilePaid(string state, string product, int daysLeft, bool expected)
    {
        var sub = new Google.Apis.AndroidPublisher.v3.Data.SubscriptionPurchaseV2
        {
            SubscriptionState = state,
            LineItems = [new Google.Apis.AndroidPublisher.v3.Data.SubscriptionPurchaseLineItem
                { ProductId = "pro_monthly", ExpiryTimeDateTimeOffset = Now.AddDays(daysLeft) }],
        };
        Assert.Equal(expected, PlayPurchases.SubscriptionPaid(sub, product, Now));
    }

    [Fact]
    public void RepliesMatchTheFirebaseJson()
    {
        Assert.Equal("""{"valid":false,"message":"Rate limit exceeded."}""",
            JsonSerializer.Serialize(new ValidationReply(false, "Rate limit exceeded.")));
        Assert.Equal("""{"valid":true,"message":"OK","entitlementToken":"a.b.c"}""",
            JsonSerializer.Serialize(new ValidationReply(true, "OK", "a.b.c")));
        // Same record ids as the Node service: lowercase hex SHA-256 of "<platform>:<token>" and "trial:<installId>".
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Es256.Sha256Hex("abc"));
        Assert.Equal(Es256.Sha256Hex("android:tok"), EntitlementRecords.PurchaseId("android", "tok"));
        Assert.Equal(Es256.Sha256Hex("trial:install"), EntitlementRecords.TrialId("install"));
    }
}
