using ExzileGames.Integrity;
using Google.Apis.AndroidPublisher.v3.Data;
using Xunit;

namespace ExzileGames.Integrity.Tests;

// The shared verifier must hash each game's requests exactly as that game's client does.
public class IntegrityServiceTests
{
    const string Id = "0123456789abcdef0123456789abcdef";
    static readonly string Subject = IntegrityRequest.Hash("product\naccount");

    [Theory]
    [InlineData(null, "old-school-fishing:store:v1")] // Old School Fishing's client sends no package
    [InlineData("com.oldschoolfishing.game", "old-school-fishing:store:v1")]
    [InlineData("com.monsterrampage.game", "monster-rampage:store:v1")]
    [InlineData("com.exzilegames.germz", "germz:store:v1")]
    public void EachGameKeepsItsRequestHash(string? package, string prefix)
    {
        var request = new IntegrityRequest("checkout", Id, Subject, "", package);
        Assert.Equal(IntegrityRequest.Hash($"{prefix}\ncheckout\n{Id}\n{Subject}"), request.RequestHash);
    }

    [Fact]
    public void PackageTravelsWithTheRequest() =>
        Assert.Contains("\"Package\":\"com.monsterrampage.game\"",
            System.Text.Json.JsonSerializer.Serialize(new IntegrityRequest("checkout", Id, Subject, "", "com.monsterrampage.game")));

    static PurchaseVerification Purchase(string subjectHash, bool subscription = false) =>
        new(new IntegrityRequest(IntegrityRequest.Purchase, Id, subjectHash, new string('t', 64)), "redchest500", "token", null, 1, subscription);

    [Fact]
    public void AcceptsBothOneTimePurchaseHashForms()
    {
        var current = Purchase(IntegrityRequest.Hash("redchest500\ntoken\n\n1\ninapp"));
        var legacy = Purchase(IntegrityRequest.Hash("redchest500\ntoken\n\n1")); // Germz and Old School Fishing clients
        Assert.True(PurchaseVerifier.ValidRequest(current));
        Assert.True(PurchaseVerifier.ValidRequest(legacy));
    }

    [Fact]
    public void SubscriptionsNeedTheTypedHash()
    {
        Assert.True(PurchaseVerifier.ValidRequest(Purchase(IntegrityRequest.Hash("redchest500\ntoken\n\n1\nsubs"), subscription: true)));
        Assert.False(PurchaseVerifier.ValidRequest(Purchase(IntegrityRequest.Hash("redchest500\ntoken\n\n1"), subscription: true)));
        Assert.False(PurchaseVerifier.ValidRequest(Purchase(IntegrityRequest.Hash("other\ntoken\n\n1"))));
    }

    [Fact]
    public void PurchaseWithoutSubscriptionFieldDeserializes()
    {
        var json = """{"Integrity":{"Action":"purchase","RequestId":"x","SubjectHash":"y","Token":"z"},"Product":"p","PurchaseToken":"t","Account":null,"Quantity":1}""";
        var request = System.Text.Json.JsonSerializer.Deserialize<PurchaseVerification>(json)!;
        Assert.False(request.Subscription);
        Assert.Null(request.Integrity.Package);
    }

    [Theory] // Germz's restore rule, kept from its own verifier.
    [InlineData("PURCHASED", "germz_char_vanguard", 1, true)]
    [InlineData("PENDING", "germz_char_vanguard", 1, false)]
    [InlineData("CANCELLED", "germz_char_vanguard", 1, false)]
    [InlineData("PURCHASED", "redchest500", 1, false)]
    [InlineData("PURCHASED", "germz_char_vanguard", 2, false)]
    public void RestoreRequiresMatchingPurchasedReceipt(string state, string product, int quantity, bool expected)
    {
        var request = new PurchaseVerification(null!, "germz_char_vanguard", "example", null, 1);
        var receipt = new ProductPurchaseV2
        {
            PurchaseStateContext = new PurchaseStateContext { PurchaseState = state },
            ProductLineItem = [new ProductLineItem { ProductId = product, ProductOfferDetails = new ProductOfferDetails
            {
                Quantity = quantity, RefundableQuantity = quantity, ConsumptionState = "CONSUMPTION_STATE_YET_TO_BE_CONSUMED"
            } }]
        };
        Assert.Equal(expected, PurchaseVerifier.Matches(receipt, request));
    }
}
