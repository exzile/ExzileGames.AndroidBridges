using ExzileGames.Integrity;
using Google.Apis.AndroidPublisher.v3.Data;
using Google.Apis.PlayIntegrity.v1.Data;
using Xunit;

namespace ExzileGames.Integrity.Tests;

// Verdict and purchase rules, moved from Old School Fishing's own verifier (its live players depend on them).
// Requests here carry no package, exactly like Old School Fishing's shipped client.
public class VerdictAndPurchaseRuleTests
{
    const string Fishing = "com.oldschoolfishing.game";
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
    static readonly IntegrityRequest Request = new(IntegrityRequest.Checkout, "98b07bf94e244176ad2bd77b3a8da736",
        IntegrityRequest.Hash("tackle_cash_500"), new string('a', 200));

    static TokenPayloadExternal RecognizedInstall() => new()
    {
        RequestDetails = new RequestDetails
        {
            RequestPackageName = Fishing,
            RequestHash = Request.RequestHash,
            TimestampMillis = Now.ToUnixTimeMilliseconds()
        },
        AppIntegrity = new AppIntegrity { PackageName = Fishing, AppRecognitionVerdict = "PLAY_RECOGNIZED" },
        AccountDetails = new AccountDetails { AppLicensingVerdict = "LICENSED" },
        DeviceIntegrity = new DeviceIntegrity { DeviceRecognitionVerdict = new[] { "MEETS_DEVICE_INTEGRITY" } }
    };

    [Fact]
    public void AcceptsFreshLicensedPlayInstallBoundToTheOperation()
    {
        Assert.Equal(Fishing, Request.App);
        Assert.True(IntegrityVerdict.ValidRequest(Request));
        Assert.Null(IntegrityVerdict.Rejection(RecognizedInstall(), Request, Now));
        Assert.Equal("request mismatch", IntegrityVerdict.Rejection(RecognizedInstall(),
            Request with { Action = IntegrityRequest.Recover }, Now));
        Assert.Equal("request mismatch", IntegrityVerdict.Rejection(RecognizedInstall(),
            Request with { SubjectHash = IntegrityRequest.Hash("other product") }, Now));
    }

    [Fact]
    public void RejectsATokenForAnotherGame()
    {
        Assert.Equal("request mismatch", IntegrityVerdict.Rejection(RecognizedInstall(),
            Request with { Package = "com.exzilegames.germz" }, Now));
    }

    [Fact]
    public void RejectsExpiredOrMissingVerdicts()
    {
        Assert.Equal("request expired", IntegrityVerdict.Rejection(RecognizedInstall(), Request, Now.AddMinutes(3)));
        Assert.Equal("request expired", IntegrityVerdict.Rejection(RecognizedInstall(), Request, Now.AddSeconds(-31)));
        Assert.Equal("request mismatch", IntegrityVerdict.Rejection(null, Request, Now));
    }

    [Fact]
    public void RejectsUnrecognizedAppUnlicensedAccountAndBasicOnlyDevice()
    {
        var payload = RecognizedInstall();
        payload.AppIntegrity.AppRecognitionVerdict = "UNRECOGNIZED_VERSION";
        Assert.Equal("unrecognized app", IntegrityVerdict.Rejection(payload, Request, Now));

        payload = RecognizedInstall();
        payload.AccountDetails.AppLicensingVerdict = "UNLICENSED";
        Assert.Equal("unlicensed app", IntegrityVerdict.Rejection(payload, Request, Now));

        payload = RecognizedInstall();
        payload.DeviceIntegrity.DeviceRecognitionVerdict = new[] { "MEETS_BASIC_INTEGRITY" };
        Assert.Equal("device integrity", IntegrityVerdict.Rejection(payload, Request, Now));
    }

    [Fact]
    public void RejectsMalformedRequestsBeforeCallingGoogle()
    {
        Assert.False(IntegrityVerdict.ValidRequest(Request with { RequestId = "" }));
        Assert.False(IntegrityVerdict.ValidRequest(Request with { Action = "save" }));
        Assert.False(IntegrityVerdict.ValidRequest(Request with { SubjectHash = "raw purchase token" }));
        Assert.False(IntegrityVerdict.ValidRequest(Request with { Token = "DEBUG_TOKEN_NOT_FOR_PRODUCTION" }));
        Assert.False(IntegrityVerdict.ValidRequest(Request with { Package = "com.example.unknown" }));
    }

    [Fact]
    public void RequiresMatchingCompletedUnconsumedPurchase()
    {
        var request = new PurchaseVerification(null!, "tackle_cash_500", "play-token", "98b07bf9-4e24-4176-ad2b-d77b3a8da736", 1);
        request = request with { Integrity = new(IntegrityRequest.Purchase, "", request.LegacySubjectHash(), "") };
        var offer = new ProductOfferDetails
        {
            ConsumptionState = "CONSUMPTION_STATE_YET_TO_BE_CONSUMED", Quantity = 1, RefundableQuantity = 1
        };
        var purchase = new ProductPurchaseV2
        {
            ObfuscatedExternalAccountId = request.Account,
            PurchaseStateContext = new() { PurchaseState = "PURCHASED" },
            ProductLineItem = new[] { new ProductLineItem { ProductId = request.Product, ProductOfferDetails = offer } }
        };
        Assert.True(PurchaseVerifier.ValidRequest(request));
        Assert.True(PurchaseVerifier.Matches(purchase, request));
        Assert.False(PurchaseVerifier.ValidRequest(request with { Quantity = 2 }));
        Assert.False(PurchaseVerifier.Matches(purchase, request with { Account = null }));
        Assert.False(PurchaseVerifier.Matches(purchase, request with { Product = "tackle_cash_1500" }));
        purchase.PurchaseStateContext.PurchaseState = "PENDING";
        Assert.False(PurchaseVerifier.Matches(purchase, request));
        purchase.PurchaseStateContext.PurchaseState = "PURCHASED";
        offer.RefundableQuantity = 0;
        Assert.False(PurchaseVerifier.Matches(purchase, request));
        offer.RefundableQuantity = 1;
        offer.ConsumptionState = "CONSUMPTION_STATE_CONSUMED";
        Assert.False(PurchaseVerifier.Matches(purchase, request));
    }
}
