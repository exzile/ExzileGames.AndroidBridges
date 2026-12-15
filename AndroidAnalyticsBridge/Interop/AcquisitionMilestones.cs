namespace AndroidAnalyticsBridge.Interop
{
    /// <summary>
    /// Where <see cref="AcquisitionMilestones"/> remembers which milestones were sent and which are
    /// waiting for a consent decision. Use <see cref="MemoryMilestoneStore"/> in tests and
    /// <c>SharedPreferencesMilestoneStore</c> on Android.
    /// </summary>
    public interface IMilestoneStore
    {
        /// <summary>True once the milestone has been logged on this install.</summary>
        bool WasSent(string name);
        /// <summary>Records that the milestone was logged and is no longer pending.</summary>
        void MarkSent(string name);
        /// <summary>Milestones reached while consent was undecided.</summary>
        IReadOnlyCollection<string> Pending { get; }
        /// <summary>Remembers a milestone until consent is decided.</summary>
        void AddPending(string name);
        /// <summary>Forgets every pending milestone (consent was refused).</summary>
        void ClearPending();
    }

    /// <summary>
    /// Once-per-install gameplay milestones for ad campaigns: tell a player who actually played
    /// (finished the tutorial, made a first catch) from one who only installed. Import the events
    /// into Google Ads (Firebase key events) as app-campaign conversions.
    /// <para>
    /// Events wait until the consent form decides: <see cref="ApplyConsent"/> with <c>true</c> sends
    /// what was waiting and enables collection, <c>false</c> discards it and disables collection,
    /// <c>null</c> (undecided) keeps it. Each name is logged at most once per install.
    /// </para>
    /// </summary>
    public sealed class AcquisitionMilestones
    {
        private readonly IAnalyticsBridge _analytics;
        private readonly IMilestoneStore _store;
        private readonly object _gate = new();
        private bool? _allowed;

        /// <summary>Creates the tracker over an analytics bridge and a persistent store.</summary>
        public AcquisitionMilestones(IAnalyticsBridge analytics, IMilestoneStore store)
        {
            _analytics = analytics ?? throw new ArgumentNullException(nameof(analytics));
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>The current consent decision: null until the consent form has answered.</summary>
        public bool? Allowed { get { lock (_gate) return _allowed; } }

        /// <summary>
        /// Reports a milestone. Logged now when consent allows it, kept until consent is decided,
        /// dropped when consent was refused, and ignored once it has been logged on this install.
        /// </summary>
        /// <param name="name">A Firebase event name: 1–40 letters, digits or underscores, starting with a
        /// letter, not using the reserved <c>firebase_</c>, <c>google_</c> or <c>ga_</c> prefixes.</param>
        public void Report(string name)
        {
            if (!IsValidName(name)) throw new ArgumentException("Not a valid Firebase event name: " + name, nameof(name));
            lock (_gate)
            {
                if (_allowed == false || _store.WasSent(name)) return;
                if (_allowed == true) Send(name);
                else _store.AddPending(name);
            }
        }

        /// <summary>
        /// Applies the consent decision (for example the analytics_storage choice of Google's UMP form).
        /// </summary>
        public void ApplyConsent(bool? allowed)
        {
            lock (_gate)
            {
                _allowed = allowed;
                _analytics.SetAnalyticsCollectionEnabled(allowed == true);
                if (allowed == true) foreach (string name in _store.Pending.ToList()) Send(name);
                else if (allowed == false) _store.ClearPending();
            }
        }

        /// <summary>True for names Firebase Analytics accepts as custom event names.</summary>
        public static bool IsValidName(string? name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 40 || !char.IsAsciiLetter(name[0])) return false;
            foreach (char c in name) if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
            return !name.StartsWith("firebase_", StringComparison.Ordinal) && !name.StartsWith("google_", StringComparison.Ordinal)
                && !name.StartsWith("ga_", StringComparison.Ordinal);
        }

        private void Send(string name)
        {
            if (_store.WasSent(name)) { _store.MarkSent(name); return; }
            _analytics.LogEvent(name);
            _store.MarkSent(name);
        }
    }

    /// <summary>An in-memory <see cref="IMilestoneStore"/> for tests and platforms without storage.</summary>
    public sealed class MemoryMilestoneStore : IMilestoneStore
    {
        private readonly HashSet<string> _sent = new(StringComparer.Ordinal);
        private readonly List<string> _pending = new();

        /// <inheritdoc/>
        public bool WasSent(string name) => _sent.Contains(name);
        /// <inheritdoc/>
        public void MarkSent(string name) { _sent.Add(name); _pending.Remove(name); }
        /// <inheritdoc/>
        public IReadOnlyCollection<string> Pending => _pending.AsReadOnly();
        /// <inheritdoc/>
        public void AddPending(string name) { if (!_pending.Contains(name)) _pending.Add(name); }
        /// <inheritdoc/>
        public void ClearPending() => _pending.Clear();
    }
}