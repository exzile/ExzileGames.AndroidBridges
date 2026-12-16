#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using ExzileGames.Integrity;
using Java.Interop;
using Xamarin.Google.Android.Play.Core.Integrity;

namespace ExzileGames.MonoGame.Mobile;

/// <summary>
/// Play Integrity attestation for store actions, checked by the shared ExzileGames IntegrityService
/// (POST /v1/verify and /v1/verify-purchase), plus its refund lookup (/v1/entitlements/revoked).
/// Opt in with ExzilePlayIntegrity=true and a reference to Xamarin.Google.Android.Play.Integrity.
/// The request format is the service's own IntegrityRequest.cs, compiled into the game, so the client and
/// the verifier always hash the same way. Without an endpoint, attestation is skipped.
/// </summary>
/// <param name="endpoint">The verifier's https URL ending in /v1/verify, or null to turn attestation off.</param>
/// <param name="projectNumber">The Google Cloud project number linked to Play Integrity.</param>
/// <param name="verifyPurchases">Also check each purchase against the Play Developer API on the server.</param>
internal sealed class AndroidPlayIntegrity(string? endpoint, string? projectNumber, bool verifyPurchases)
{
    const string Tag = "ExzileIntegrity";
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false });
    readonly SemaphoreSlim providerGate = new(1);
    IStandardIntegrityManagerStandardIntegrityTokenProvider? provider;

    /// <summary>True when the build names a verifier.</summary>
    public bool Configured => !string.IsNullOrEmpty(endpoint);

    /// <summary>True when purchases are also verified on the server.</summary>
    public bool PurchaseVerificationEnabled => Configured && verifyPurchases;
    /// <summary>Asks the refund service which of these receipt ids Google Play refunded. Empty when unreachable.</summary>
    public async Task<string[]> Refunded(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0 || !Uri.TryCreate(endpoint, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps) return [];
        var found = new List<string>();
        try
        {
            foreach (var batch in ids.Chunk(100))
            {
                var body = new System.Text.Json.Nodes.JsonObject { ["ids"] = new System.Text.Json.Nodes.JsonArray(batch.Select(id => (System.Text.Json.Nodes.JsonNode?)id).ToArray()) };
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
                using var response = await Http.PostAsync(new Uri(url, "/v1/entitlements/revoked"), content, deadline.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) { Android.Util.Log.Warn(Tag, "refunds: " + (int)response.StatusCode); return [.. found]; }
                using var reply = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));
                if (reply.RootElement.TryGetProperty("revoked", out var revoked) && revoked.ValueKind == System.Text.Json.JsonValueKind.Array)
                    found.AddRange(revoked.EnumerateArray().Select(e => e.GetString()).Where(id => id != null && ids.Contains(id))!);
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            Android.Util.Log.Warn(Tag, "refunds: " + e.GetType().Name);
        }
        return [.. found];
    }

    /// <summary>Attests a store action (IntegrityRequest.Checkout or Recover) about this subject.</summary>
    public Task Verify(string action, string subject) => Configured ? Send(action, IntegrityRequest.Hash(subject), null) : Task.CompletedTask;

    /// <summary>Attests a purchase and has the server check it with Google Play.</summary>
    public Task VerifyPurchase(string product, string purchaseToken, string? account, int quantity, bool subscription)
    {
        var purchase = new PurchaseVerification(null!, product, purchaseToken, account, quantity, subscription);
        return Send(IntegrityRequest.Purchase, purchase.SubjectHash(), purchase);
    }

    async Task Send(string action, string subjectHash, PurchaseVerification? purchase)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.AbsolutePath != "/v1/verify" || !string.IsNullOrEmpty(url.UserInfo) ||
            !long.TryParse(projectNumber, out var project) || project <= 0)
            throw new InvalidOperationException("Google Play store verification is unavailable in this build.");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var request = new IntegrityRequest(action, Guid.NewGuid().ToString("N"), subjectHash, "", Application.Context.PackageName);
        try
        {
            string token = await GetToken(project, request.RequestHash, deadline.Token).ConfigureAwait(false);
            request = request with { Token = token };
            using var response = purchase == null
                ? await Http.PostAsJsonAsync(url, request, ExzileIntegrityJson.Default.IntegrityRequest, deadline.Token).ConfigureAwait(false)
                : await Http.PostAsJsonAsync(new Uri(url, "/v1/verify-purchase"), purchase with { Integrity = request },
                    ExzileIntegrityJson.Default.PurchaseVerification, deadline.Token).ConfigureAwait(false);
            Android.Util.Log.Info(Tag, $"{action}: {(int)response.StatusCode}");
            if (response.StatusCode == HttpStatusCode.NoContent) return;
            if (response.StatusCode == HttpStatusCode.Forbidden)
                throw new InvalidOperationException(purchase != null ? "Google Play could not verify this purchase. Try Restore / Refresh."
                    : "Google Play could not verify this installation. Open the game from Google Play and try again.");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or Java.Lang.Exception)
        {
            Android.Util.Log.Warn(Tag, $"{action}: {e.GetType().Name}");
        }
        throw new InvalidOperationException("Google Play verification is unavailable. Try again in a moment.");
    }

    async Task<string> GetToken(long projectNumber, string requestHash, CancellationToken cancellation)
    {
        await providerGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (provider == null)
            {
                using var manager = IntegrityManagerFactory.CreateStandard(Application.Context)!;
                using var prepare = StandardIntegrityManagerPrepareIntegrityTokenRequest.InvokeBuilder()!
                    .SetCloudProjectNumber(projectNumber)!.Build()!;
                provider = await Await(manager.PrepareIntegrityToken(prepare)!, cancellation,
                    result => result.JavaCast<IStandardIntegrityManagerStandardIntegrityTokenProvider>()).ConfigureAwait(false);
            }
            using var request = StandardIntegrityManagerStandardIntegrityTokenRequest.InvokeBuilder()!
                .SetRequestHash(requestHash)!.Build()!;
            return await Await(provider.Request(request)!, cancellation, result =>
            {
                using var response = result.JavaCast<StandardIntegrityManagerStandardIntegrityToken>();
                return response.Token() ?? throw new InvalidOperationException("Google Play returned an empty integrity token.");
            }).ConfigureAwait(false);
        }
        catch
        {
            provider?.Dispose();
            provider = null;
            throw;
        }
        finally { providerGate.Release(); }
    }

    static async Task<T> Await<T>(Android.Gms.Tasks.Task task, CancellationToken cancellation, Func<Java.Lang.Object, T> convert)
    {
        using (task)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            task.AddOnSuccessListener(new SuccessListener<T>(completion, convert));
            task.AddOnFailureListener(new FailureListener<T>(completion));
            using var registration = cancellation.Register(() => completion.TrySetCanceled(cancellation));
            return await completion.Task.ConfigureAwait(false);
        }
    }

    sealed class SuccessListener<T>(TaskCompletionSource<T> completion, Func<Java.Lang.Object, T> convert)
        : Java.Lang.Object, Android.Gms.Tasks.IOnSuccessListener
    {
        public void OnSuccess(Java.Lang.Object? result)
        {
            if (completion.Task.IsCompleted) return;
            try { completion.TrySetResult(convert(result ?? throw new InvalidOperationException("Google Play returned no result."))); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
    }

    sealed class FailureListener<T>(TaskCompletionSource<T> completion) : Java.Lang.Object, Android.Gms.Tasks.IOnFailureListener
    {
        public void OnFailure(Java.Lang.Exception e) => completion.TrySetException(e);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IntegrityRequest))]
[JsonSerializable(typeof(PurchaseVerification))]
internal partial class ExzileIntegrityJson : JsonSerializerContext { }
