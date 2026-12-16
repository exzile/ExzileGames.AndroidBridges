using System.Net;
using System.Threading.RateLimiting;
using Google;
using Google.Apis.AndroidPublisher.v3;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.PlayIntegrity.v1;
using Google.Apis.PlayIntegrity.v1.Data;
using Google.Apis.Services;
using Microsoft.AspNetCore.RateLimiting;
using ExzileGames.Integrity;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16 * 1024);
builder.Services.AddSingleton(_ => CreateGoogleClient());
builder.Services.AddSingleton(_ => PurchaseVerifier.CreateClient());
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddTokenBucketLimiter("verify", limit =>
    {
        limit.TokenLimit = 12;
        limit.TokensPerPeriod = 4;
        limit.ReplenishmentPeriod = TimeSpan.FromSeconds(1);
        limit.AutoReplenishment = true;
    });
});

var app = builder.Build();
app.UseRateLimiter();
app.MapGet("/health", () => Results.NoContent());
app.MapPost("/v1/verify", (IntegrityRequest request, IServiceProvider services, CancellationToken aborted) =>
    request.Action == IntegrityRequest.Purchase ? Task.FromResult(Results.BadRequest()) : Verify(request, services, aborted)).RequireRateLimiting("verify");
app.MapPost("/v1/verify-purchase", VerifyPurchase).RequireRateLimiting("verify");
app.Run();

static async Task<PlayIntegrityService> CreateGoogleClient()
{
    var credential = await GoogleCredential.GetApplicationDefaultAsync();
    return new PlayIntegrityService(new BaseClientService.Initializer
    {
        ApplicationName = "ExzileGames Integrity",
        HttpClientInitializer = credential.CreateScoped(PlayIntegrityService.Scope.Playintegrity)
    });
}

async Task<IResult> Verify(IntegrityRequest request, IServiceProvider services, CancellationToken aborted)
{
    if (!IntegrityVerdict.ValidRequest(request)) return Results.BadRequest();

    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
    deadline.CancelAfter(TimeSpan.FromSeconds(12));
    try
    {
        var google = await services.GetRequiredService<Task<PlayIntegrityService>>().WaitAsync(deadline.Token);
        var decoded = await google.V1.DecodeIntegrityToken(new DecodeIntegrityTokenRequest { IntegrityToken = request.Token },
            request.App).ExecuteAsync(deadline.Token);
        var rejection = IntegrityVerdict.Rejection(decoded.TokenPayloadExternal, request, DateTimeOffset.UtcNow);
        if (rejection == null)
        {
            app.Logger.LogInformation("Play Integrity accepted {Action}", request.Action);
            return Results.NoContent();
        }
        app.Logger.LogInformation("Play Integrity rejected {Action}: {Reason}", request.Action, rejection);
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }
    catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.BadRequest)
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }
    catch (Exception e) when (!aborted.IsCancellationRequested &&
        e is GoogleApiException or HttpRequestException or InvalidOperationException or OperationCanceledException or TokenResponseException)
    {
        app.Logger.LogWarning("Google Play verification unavailable: {ErrorType} {Status}",
            e.GetType().Name, (e as GoogleApiException)?.HttpStatusCode);
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
}

async Task<IResult> VerifyPurchase(PurchaseVerification request, IServiceProvider services, CancellationToken aborted)
{
    if (!PurchaseVerifier.ValidRequest(request)) return Results.BadRequest();
    var attestation = await Verify(request.Integrity, services, aborted);
    if (attestation is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent }) return attestation;
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
    deadline.CancelAfter(TimeSpan.FromSeconds(18));
    try
    {
        var google = await services.GetRequiredService<Task<AndroidPublisherService>>().WaitAsync(deadline.Token);
        bool matches = request.Subscription
            ? PurchaseVerifier.Matches(await google.Purchases.Subscriptionsv2.Get(request.Integrity.App, request.PurchaseToken)
                .ExecuteAsync(deadline.Token), request)
            : PurchaseVerifier.Matches(await google.Purchases.Productsv2.Getproductpurchasev2(request.Integrity.App, request.PurchaseToken)
                .ExecuteAsync(deadline.Token), request);
        return matches ? Results.NoContent() : Results.StatusCode(StatusCodes.Status403Forbidden);
    }
    catch (GoogleApiException e) when (e.HttpStatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Gone)
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }
    catch (Exception e) when (!aborted.IsCancellationRequested &&
        e is GoogleApiException or HttpRequestException or InvalidOperationException or OperationCanceledException or TokenResponseException)
    {
        app.Logger.LogWarning("Google Play purchase verification unavailable: {ErrorType} {Status}",
            e.GetType().Name, (e as GoogleApiException)?.HttpStatusCode);
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
}
