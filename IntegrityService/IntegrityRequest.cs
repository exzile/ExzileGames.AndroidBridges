#nullable enable
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace ExzileGames.Integrity;

/// <summary>
/// A Play Integrity check for a store action, as each game's Android client sends it. The client asks Google for a
/// token bound to <see cref="RequestHash"/>; this service decodes the token and checks the binding.
/// <see cref="Package"/> names the app. Clients that predate the field (Germz, Old School Fishing) leave it out, so a
/// deployment sets DEFAULT_PACKAGE to the one game it serves.
/// </summary>
internal sealed record IntegrityRequest(string Action, string RequestId, string SubjectHash, string Token, string? Package = null)
{
    /// <summary>The package for requests without one: the DEFAULT_PACKAGE environment variable, else Old School Fishing.</summary>
    public static readonly string DefaultPackage =
        Environment.GetEnvironmentVariable("DEFAULT_PACKAGE") is { Length: > 0 } package ? package : "com.oldschoolfishing.game";

    /// <summary>Each game's request-hash prefix, exactly as its client hashes it.</summary>
    public static readonly IReadOnlyDictionary<string, string> Prefixes = new Dictionary<string, string>
    {
        ["com.oldschoolfishing.game"] = "old-school-fishing:store:v1",
        ["com.monsterrampage.game"] = "monster-rampage:store:v1",
        ["com.exzilegames.germz"] = "germz:store:v1",
    };

    [JsonIgnore]
    public string App => Package ?? DefaultPackage;

    public const string Checkout = "checkout";
    public const string Recover = "recover";
    public const string Purchase = "purchase";

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [JsonIgnore]
    public string RequestHash => Hash($"{(Prefixes.TryGetValue(App, out var prefix) ? prefix : App + ":store:v1")}\n{Action}\n{RequestId}\n{SubjectHash}");
}

/// <summary>A purchase to check against the Play Developer API; <see cref="Subscription"/> selects the subscriptions API.</summary>
internal sealed record PurchaseVerification(IntegrityRequest Integrity, string Product, string PurchaseToken, string? Account, int Quantity, bool Subscription = false)
{
    public string SubjectHash() => IntegrityRequest.Hash(FormattableString.Invariant($"{Product}\n{PurchaseToken}\n{Account}\n{Quantity}\n{(Subscription ? "subs" : "inapp")}"));

    /// <summary>The one-time-product hash of clients that predate subscriptions (Germz, Old School Fishing): no type line.</summary>
    public string LegacySubjectHash() => IntegrityRequest.Hash(FormattableString.Invariant($"{Product}\n{PurchaseToken}\n{Account}\n{Quantity}"));

    /// <summary>Whether the integrity token was bound to this purchase, in either hash form a client may use.</summary>
    [JsonIgnore]
    public bool BoundToIntegrity => Integrity?.SubjectHash is { } bound &&
        (bound == SubjectHash() || (!Subscription && bound == LegacySubjectHash()));
}
