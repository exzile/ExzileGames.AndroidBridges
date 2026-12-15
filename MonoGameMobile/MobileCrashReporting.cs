#nullable enable
using System;
using System.Linq;
using System.Reflection;
using Sentry;

namespace ExzileGames.MonoGame.Mobile;

/// <summary>
/// Shared Sentry crash reporting for Exzile Games mobile heads (Android and iOS).
/// Compiled into the game when its project sets SentryDsn (see ExzileGames.MonoGame.Mobile.targets).
/// Settings come from the game's own assembly metadata: SentryDsn, SentryRelease, SentryDistribution.
/// Privacy defaults: no PII, no Logcat or screenshots, no performance tracing.
/// </summary>
internal static class MobileCrashReporting
{
    private static readonly object Gate = new();
    private static bool _started;
    private static bool _active;

    /// <summary>True once Sentry has started for this process.</summary>
    internal static bool IsActive => _active;

    /// <summary>Starts crash reporting once per process. Safe to call more than once.</summary>
    /// <param name="game">Short game tag shown on every event, for example "germz".</param>
    internal static bool Initialize(string game)
    {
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
            if (string.IsNullOrWhiteSpace(dsn)) return false;

            SentrySdk.Init(options =>
            {
                options.Dsn = dsn;
                options.Release = Value("SentryRelease");
                options.Distribution = Value("SentryDistribution");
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
    }

    /// <summary>Records a step that will be attached to the next report.</summary>
    internal static void Breadcrumb(string operation)
    {
        if (!_active) return;
        try { SentrySdk.AddBreadcrumb(operation, "game", level: BreadcrumbLevel.Info); }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
    }

    /// <summary>Reports a handled exception. Set recovered when the game carried on after it.</summary>
    internal static void Capture(Exception exception, string operation, bool recovered = false)
    {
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
    }

    /// <summary>Sends pending reports, for example before the app is suspended.</summary>
    internal static void Flush(TimeSpan timeout)
    {
        if (!_active) return;
        try { SentrySdk.Flush(timeout); }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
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
