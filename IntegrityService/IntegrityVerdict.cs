using Google.Apis.PlayIntegrity.v1.Data;

namespace ExzileGames.Integrity;

internal static class IntegrityVerdict
{
    /// <summary>The games this verifier accepts: the GAMES environment variable (comma-separated packages), else every known game.</summary>
    public static readonly HashSet<string> Games = (Environment.GetEnvironmentVariable("GAMES") is { Length: > 0 } list
        ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : IntegrityRequest.Prefixes.Keys).ToHashSet(StringComparer.Ordinal);

    public static bool ValidRequest(IntegrityRequest request) =>
        Games.Contains(request.App) &&
        request.Action is IntegrityRequest.Checkout or IntegrityRequest.Recover or IntegrityRequest.Purchase &&
        Guid.TryParseExact(request.RequestId, "N", out _) &&
        request.SubjectHash is { Length: 64 } && request.SubjectHash.All(Uri.IsHexDigit) &&
        request.Token is { Length: >= 64 and <= 10_240 } && !request.Token.Any(char.IsWhiteSpace);

    /// <summary>Why the verdict is rejected, or null when the request came from a Play-recognized, licensed install on a genuine device.</summary>
    public static string? Rejection(TokenPayloadExternal? payload, IntegrityRequest request, DateTimeOffset now)
    {
        var details = payload?.RequestDetails;
        if (details?.RequestPackageName != request.App || details.RequestHash != request.RequestHash)
            return "request mismatch";

        long timestamp = details.TimestampMillis ?? 0;
        if (timestamp < now.AddMinutes(-2).ToUnixTimeMilliseconds() ||
            timestamp > now.AddSeconds(30).ToUnixTimeMilliseconds())
            return "request expired";

        if (payload?.AppIntegrity?.AppRecognitionVerdict != "PLAY_RECOGNIZED" ||
            payload.AppIntegrity.PackageName != request.App)
            return "unrecognized app";

        if (payload.AccountDetails?.AppLicensingVerdict != "LICENSED") return "unlicensed app";
        if (payload.DeviceIntegrity?.DeviceRecognitionVerdict?.Contains("MEETS_DEVICE_INTEGRITY") != true)
            return "device integrity";

        return null;
    }
}
