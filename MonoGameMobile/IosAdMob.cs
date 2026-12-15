#nullable enable
using System;
using System.Threading.Tasks;
using Cats.Google.MobileAds;
using Cats.Google.UserMessagingPlatform;
using Foundation;
using UIKit;

namespace ExzileGames.MonoGame.Mobile;

/// <summary>
/// Google AdMob rewarded and interstitial ads for MonoGame iOS games, behind Google's consent form (UMP).
/// Shared by the ExzileGames games: compiled into an iOS head that sets <c>ExzileIosAdMob=true</c> and
/// references Cats.Google.iOS.AdMob and Cats.Google.iOS.UserMessagingPlatform.
/// <para>
/// Ads load only after consent allows them, are non-personalized, and are renewed before AdMob's
/// one-hour cache limit. Debug and simulator builds use Google's demo units. Everything runs on the
/// main thread; callers may use it from any thread.
/// </para>
/// </summary>
internal sealed class IosAdMob : IDisposable
{
    const string DemoRewardUnit = "ca-app-pub-3940256099942544/1712485313";
    const string DemoInterstitialUnit = "ca-app-pub-3940256099942544/4411468910";
    static readonly TimeSpan CacheAge = TimeSpan.FromMinutes(55);
    static readonly NSString ContentDelegateKey = new("fullScreenContentDelegate");

    readonly Func<UIViewController?> presenter;
    readonly string rewardUnit, interstitialUnit;
    RewardedAd? rewarded;
    InterstitialAd? interstitial;
    ContentCallbacks? callbacks;
    DateTime rewardLoadedAt, interstitialLoadedAt, rewardRetryAt, interstitialRetryAt;
    TaskCompletionSource<bool>? presentation;
    bool started, initialized, loadingReward, loadingInterstitial;
    volatile bool disposed, busy, showing, rewardReady, privacyRequired;
    int generation;

    /// <param name="presenter">The view controller that presents forms and ads (usually the game window's root).</param>
    /// <param name="rewardUnit">The production rewarded unit ID.</param>
    /// <param name="interstitialUnit">The production interstitial unit ID.</param>
    public IosAdMob(Func<UIViewController?> presenter, string rewardUnit, string interstitialUnit)
    {
        this.presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        this.rewardUnit = UseDemoAds ? DemoRewardUnit : rewardUnit;
        this.interstitialUnit = UseDemoAds ? DemoInterstitialUnit : interstitialUnit;
    }

#if DEBUG
    static bool UseDemoAds => true;
#else
    static bool UseDemoAds => ObjCRuntime.Runtime.Arch == ObjCRuntime.Arch.SIMULATOR;
#endif

    /// <summary>Receives the analytics consent decision: true, false, or null while it is unknown.</summary>
    public Action<bool?>? AnalyticsConsentChanged { get; set; }
    /// <summary>A rewarded ad is loaded and nothing else is on screen.</summary>
    public bool RewardedReady => rewardReady && !busy && !showing && !disposed;
    /// <summary>The consent form requires an "Ad privacy" entry point (EEA, UK and similar).</summary>
    public bool PrivacyOptionsRequired => privacyRequired && !disposed;
    /// <summary>A full-screen ad or consent form is showing.</summary>
    public bool PresentingFullScreen => showing || busy;

    static ConsentInformation Consent => ConsentInformation.SharedInstance;
    static void OnUi(Action action) => UIApplication.SharedApplication.BeginInvokeOnMainThread(action);

    /// <summary>Requests consent (showing the form where required), then starts the SDK and preloads ads.</summary>
    public void Prepare() => OnUi(() =>
    {
        if (disposed || busy || presenter() == null) return;
        if (started) { Preload(); return; }
        started = busy = true;
        Consent.RequestConsentInfoUpdateWithParameters(new RequestParameters(), error => OnUi(() =>
        {
            if (disposed) return;
            if (error != null || presenter() is not { } vc) { FinishConsent(error != null); return; }
            ConsentForm.LoadAndPresentIfRequiredFromViewController(vc, formError => OnUi(() => FinishConsent(formError != null)));
        }));
    });

    void FinishConsent(bool failed)
    {
        if (disposed) return;
        busy = false;
        privacyRequired = Consent.PrivacyOptionsRequirementStatus == PrivacyOptionsRequirementStatus.Required;
        ReportAnalyticsConsent(failed);
        if (!Consent.CanRequestAds) return;
        if (initialized) { Preload(); return; }
        var sdk = MobileAds.SharedInstance;
        sdk.DisableMediationInitialization();
        sdk.RequestConfiguration.PublisherPrivacyPersonalizationState = PublisherPrivacyPersonalizationState.Disabled;
        sdk.RequestConfiguration.CoarseLocationCollectionEnabled = false;
        sdk.RequestConfiguration.SetPublisherFirstPartyIdEnabled(false);
        sdk.Start(_ => OnUi(() => { initialized = true; Preload(); }));
    }

    /// <summary>
    /// Analytics follow the consent mode's analytics_storage choice, the fourth digit of the UMP
    /// consent-mode value (1 or 3 granted, 2 denied, 4 not required when no consent is needed).
    /// </summary>
    void ReportAnalyticsConsent(bool failed)
    {
        try
        {
            string choices = NSUserDefaults.StandardUserDefaults.StringForKey("UMP_consentModeValues") ?? "";
            bool notRequired = Consent.ConsentStatus == ConsentStatus.NotRequired;
            bool? allowed = choices.Length == 4 && choices[3] == '2' ? false : failed ? null : choices.Length == 4 ? choices[3] switch
            {
                '1' or '3' => true,
                '4' when notRequired => true,
                _ => null
            } : notRequired ? true : null;
            AnalyticsConsentChanged?.Invoke(allowed);
        }
        catch (Exception ex) { Console.WriteLine("IosAdMob consent: " + ex.Message); }
    }

    /// <summary>Shows Google's privacy options form when <see cref="PrivacyOptionsRequired"/>.</summary>
    public void ShowPrivacyOptions() => OnUi(() =>
    {
        if (!PrivacyOptionsRequired || busy || showing || presenter() is not { } vc) return;
        busy = true;
        generation++;
        rewarded = null; interstitial = null; rewardReady = false;
        ConsentForm.PresentPrivacyOptionsFormFromViewController(vc, error => OnUi(() => FinishConsent(error != null)));
    });

    void Preload()
    {
        if (disposed || busy || showing || !initialized || !Consent.CanRequestAds) return;
        var now = DateTime.UtcNow;
        if (rewarded != null && now - rewardLoadedAt >= CacheAge) { rewarded = null; rewardReady = false; }
        if (interstitial != null && now - interstitialLoadedAt >= CacheAge) interstitial = null;
        int requested = generation;
        if (rewarded == null && !loadingReward && now >= rewardRetryAt)
        {
            loadingReward = true;
            RewardedAd.Load(rewardUnit, Request.GetDefaultRequest(), (ad, error) => OnUi(() =>
            {
                loadingReward = false;
                if (disposed) return;
                if (generation != requested) { Preload(); return; }
                if (ad == null) { rewardRetryAt = DateTime.UtcNow.AddMinutes(1); Console.WriteLine("IosAdMob rewarded: " + error?.LocalizedDescription); return; }
                rewarded = ad; rewardLoadedAt = DateTime.UtcNow; rewardReady = true;
            }));
        }
        if (interstitial == null && !loadingInterstitial && now >= interstitialRetryAt)
        {
            loadingInterstitial = true;
            InterstitialAd.Load(interstitialUnit, Request.GetDefaultRequest(), (ad, error) => OnUi(() =>
            {
                loadingInterstitial = false;
                if (disposed) return;
                if (generation != requested) { Preload(); return; }
                if (ad == null) { interstitialRetryAt = DateTime.UtcNow.AddMinutes(1); Console.WriteLine("IosAdMob interstitial: " + error?.LocalizedDescription); return; }
                interstitial = ad; interstitialLoadedAt = DateTime.UtcNow;
            }));
        }
    }

    /// <summary>Shows the loaded rewarded ad; true when the player earned the reward.</summary>
    public Task<bool> ShowRewarded() => Present(finish =>
    {
        if (!RewardedReady || rewarded is not { } ad || DateTime.UtcNow - rewardLoadedAt >= CacheAge || presenter() is not { } vc) return false;
        rewarded = null; rewardReady = false;
        bool earned = false;
        Watch(ad, () => finish(earned), () => finish(false));
        ad.Present(vc, () => earned = true);
        return true;
    });

    /// <summary>Shows the loaded interstitial, if there is one; completes when it closes.</summary>
    public Task ShowInterstitial() => Present(finish =>
    {
        if (interstitial is not { } ad || DateTime.UtcNow - interstitialLoadedAt >= CacheAge || presenter() is not { } vc) return false;
        interstitial = null;
        Watch(ad, () => finish(true), () => finish(false));
        ad.Present(vc);
        return true;
    });

    void Watch(NSObject ad, Action dismissed, Action failed)
    {
        callbacks = new ContentCallbacks(dismissed, failed);
        ad.SetValueForKey(callbacks, ContentDelegateKey);
    }

    Task<bool> Present(Func<Action<bool>, bool> show)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        OnUi(() =>
        {
            if (disposed || busy || showing) { result.TrySetResult(false); return; }
            presentation = result;
            showing = true;
            bool shown;
            try { shown = show(Finish); }
            catch (Exception ex) { Console.WriteLine("IosAdMob present: " + ex.Message); shown = false; }
            if (!shown) Finish(false);
        });
        return result.Task;
    }

    void Finish(bool value)
    {
        var done = presentation;
        presentation = null;
        callbacks = null;
        showing = false;
        done?.TrySetResult(value);
        Preload();
    }

    sealed class ContentCallbacks(Action dismissed, Action failed) : FullScreenContentDelegate
    {
        public override void DidDismissFullScreenContent(FullScreenPresentingAd ad) => dismissed();
        public override void DidFailToPresentFullScreenContent(FullScreenPresentingAd ad, NSError error) => failed();
    }

    public void Dispose()
    {
        disposed = true;
        rewarded = null; interstitial = null; rewardReady = false;
        AnalyticsConsentChanged = null;
        OnUi(() => Finish(false));
    }
}