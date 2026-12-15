#nullable enable
using System;
#if EXZILE_SENTRY
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Sentry;
#endif

namespace ExzileGames.MonoGame.Mobile;

/// <summary>
/// Shared Sentry crash reporting for Exzile Games mobile heads (Android and iOS).
/// Always compiled into mobile heads; Sentry is active only when the game sets SentryDsn and references
/// the Sentry package (the targets then define EXZILE_SENTRY). Without a DSN every call is a no-op.
/// Settings come from the game's own assembly metadata: SentryDsn, SentryRelease, SentryDistribution.
/// Privacy defaults: no PII, no Logcat or screenshots, no performance tracing.
/// </summary>
internal static class MobileCrashReporting
{
#if EXZILE_SENTRY
    private static readonly object Gate = new();
    private static bool _started;
#endif
    private static bool _active;

    /// <summary>True once Sentry has started for this process.</summary>
    internal static bool IsActive => _active;

    /// <summary>Starts crash reporting once per process. Safe to call more than once.</summary>
    /// <param name="game">Short game tag shown on every event, for example "germz".</param>
    internal static bool Initialize(string game)
    {
#if EXZILE_SENTRY
        lock (Gate)
        {
            if (_started) return _active;
            _started = true;
        }

        try
        {
            var metadata = typeof(MobileCrashReporting).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
            string? Value(string key) => metadata.FirstOrDefault(item => item.Key == key)?.Value;
            string? dsn = Value("SentryDsn");
            string? release = Value("SentryRelease");
            string? distribution = Value("SentryDistribution");
#if IOS
            // iOS heads often keep the bundle id and versions only in Info.plist; read them at runtime
            // when the build-time release is incomplete (for example "@+" or "id@+").
            if (string.IsNullOrWhiteSpace(release) || release.StartsWith('@') || release.EndsWith('+') || release.Contains("@+"))
            {
                var bundle = Foundation.NSBundle.MainBundle;
                string? version = bundle.ObjectForInfoDictionary("CFBundleShortVersionString")?.ToString();
                string? build = bundle.ObjectForInfoDictionary("CFBundleVersion")?.ToString();
                release = $"{bundle.BundleIdentifier}@{version}+{build}";
                distribution = build;
            }
#endif
            if (string.IsNullOrWhiteSpace(dsn)) return false;

            SentrySdk.Init(options =>
            {
                options.Dsn = dsn;
                options.Release = release;
                options.Distribution = distribution;
#if DEBUG
                options.Environment = "development";
#else
                options.Environment = "production";
#endif
                options.SendDefaultPii = false;
                options.AttachStacktrace = true;
                options.AutoSessionTracking = true;
                options.IsGlobalModeEnabled = true;
                // Error reports and ANRs are useful; tracing every game frame is not.
                options.TracesSampleRate = 0;
                // Avoid copying player data from the screen or Logcat into reports.
                options.Native.AttachScreenshot = false;
#if ANDROID
                options.Android.LogCatIntegration = Sentry.Android.LogCatIntegrationType.None;
#elif IOS
                options.Native.EnableAutoBreadcrumbTracking = false;
                options.Native.EnableAutoPerformanceTracing = false;
#endif
            });
            SentrySdk.ConfigureScope(scope => scope.SetTag("game", game));
            _active = SentrySdk.IsEnabled;
            return _active;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Crash reporting unavailable: {ex.GetType().Name}");
            return false;
        }
#else
        return false;
#endif
    }

    /// <summary>Records a step that will be attached to the next report.</summary>
    internal static void Breadcrumb(string operation)
    {
#if EXZILE_SENTRY
        if (!_active) return;
        try { SentrySdk.AddBreadcrumb(operation, "game", level: BreadcrumbLevel.Info); }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
#endif
    }

    /// <summary>Reports a handled exception. Set recovered when the game carried on after it.</summary>
    internal static void Capture(Exception exception, string operation, bool recovered = false)
    {
#if EXZILE_SENTRY
        if (!_active) return;
        try
        {
            SentrySdk.CaptureException(exception, scope =>
            {
                scope.SetTag("operation", operation);
                if (recovered) scope.SetTag("recovered", "true");
            });
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
#endif
    }

#if EXZILE_SENTRY
    private static readonly HashSet<string> CapturedOnce = new(StringComparer.Ordinal);
#endif

    /// <summary>
    /// Reports a handled exception only the first time this operation fails in the process,
    /// so a failure that repeats every frame or every retry does not flood Sentry.
    /// </summary>
    internal static void CaptureOnce(Exception exception, string operation, bool recovered = false)
    {
#if EXZILE_SENTRY
        if (!_active) return;
        lock (CapturedOnce)
            if (!CapturedOnce.Add(operation)) return;
        Capture(exception, operation, recovered);
#endif
    }

    /// <summary>Sends pending reports, for example before the app is suspended.</summary>
    internal static void Flush(TimeSpan timeout)
    {
#if EXZILE_SENTRY
        if (!_active) return;
        try { SentrySdk.Flush(timeout); }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
#endif
    }

#if DEBUG
    /// <summary>
    /// QA only: "handled" sends a test exception; "crash" (Android) throws an unhandled one.
    /// Not compiled into release builds.
    /// </summary>
    internal static void VerifyForDevelopment(string? mode, string game)
    {
        if (!_active || (mode != "handled" && mode != "crash")) return;
        Breadcrumb("sentry_verification:" + mode);
#if ANDROID
        if (mode == "crash")
            throw new InvalidOperationException($"{game} Sentry QA unhandled crash");
#endif
        if (mode != "handled") return;
        try { throw new InvalidOperationException($"{game} Sentry QA handled exception"); }
        catch (Exception ex) { Capture(ex, "sentry_verification"); }
        Flush(TimeSpan.FromSeconds(5));
    }
#endif
}
