namespace AndroidAnalyticsBridge.Interop;

public interface IConsentMilestoneStore
{
    bool WasSent(string name);
    IEnumerable<string> Pending();
    void Queue(string name);
    void Finish(string name, bool sent);
}

/// <summary>One instance per milestone store. Apply the game's consent decision before sending events.</summary>
public sealed class ConsentMilestones(IAnalyticsBridge analytics, IConsentMilestoneStore store)
{
    readonly object gate = new();
    bool? allowed;

    public void Report(string name)
    {
        lock (gate)
        {
            if (allowed == false || store.WasSent(name)) return;
            store.Queue(name);
            if (allowed == true) Send(name);
        }
    }

    public void ApplyConsent(bool? decision)
    {
        lock (gate)
        {
            allowed = null;
            if (decision == false)
            {
                allowed = false;
                foreach (var name in store.Pending().ToArray()) store.Finish(name, false);
            }
            analytics.SetAnalyticsCollectionEnabled(decision == true);
            allowed = decision;
            if (decision == true)
                foreach (var name in store.Pending().ToArray()) Send(name);
        }
    }

    void Send(string name)
    {
        if (!store.WasSent(name)) analytics.LogEvent(name);
        store.Finish(name, true);
    }

#if ANDROID
    public static ConsentMilestones ForActivity(Android.App.Activity activity, string preferencesName) =>
        new(new AndroidAnalyticsBridgeImpl(activity), new PreferenceStore(activity, preferencesName));

    sealed class PreferenceStore(Android.App.Activity activity, string name) : IConsentMilestoneStore
    {
        readonly Android.Content.ISharedPreferences preferences =
            activity.GetSharedPreferences(name, Android.Content.FileCreationMode.Private)!;
        const string Prefix = "pending:";
        public bool WasSent(string key) => preferences.GetBoolean(key, false);
        public IEnumerable<string> Pending() => preferences.All!.Keys
            .Where(k => k.StartsWith(Prefix, StringComparison.Ordinal)).Select(k => k[Prefix.Length..]);
        public void Queue(string key) => preferences.Edit()!.PutBoolean(Prefix + key, true)!.Apply();
        public void Finish(string key, bool sent)
        {
            using var edit = preferences.Edit()!;
            if (sent) edit.PutBoolean(key, true);
            edit.Remove(Prefix + key);
            edit.Apply();
        }
    }
#endif
}
