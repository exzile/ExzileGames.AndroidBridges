#if ANDROID
using Android.Content;

namespace AndroidAnalyticsBridge.Interop
{
    /// <summary>
    /// Keeps <see cref="AcquisitionMilestones"/> state in Android SharedPreferences: a sent milestone is
    /// stored as <c>name = true</c> and a waiting one as <c>pending:name = true</c> (the layout Old School
    /// Fishing's acquisition analytics already uses, so its saved state carries over).
    /// </summary>
    public sealed class SharedPreferencesMilestoneStore : IMilestoneStore
    {
        private const string PendingPrefix = "pending:";
        private readonly ISharedPreferences _preferences;

        /// <summary>Opens (or creates) the private preferences file that holds the milestones.</summary>
        /// <param name="context">Any Android context; the application context is used.</param>
        /// <param name="fileName">The preferences file name.</param>
        public SharedPreferencesMilestoneStore(Context context, string fileName = "acquisition-milestones")
        {
            ArgumentNullException.ThrowIfNull(context);
            _preferences = (context.ApplicationContext ?? context).GetSharedPreferences(fileName, FileCreationMode.Private)
                ?? throw new InvalidOperationException("SharedPreferences are unavailable.");
        }

        /// <inheritdoc/>
        public bool WasSent(string name) => _preferences.GetBoolean(name, false);

        /// <inheritdoc/>
        public void MarkSent(string name) => _preferences.Edit()!.PutBoolean(name, true)!.Remove(PendingPrefix + name)!.Apply();

        /// <inheritdoc/>
        public IReadOnlyCollection<string> Pending => _preferences.All?.Keys
            .Where(k => k.StartsWith(PendingPrefix, StringComparison.Ordinal)).Select(k => k[PendingPrefix.Length..]).ToList()
            ?? new List<string>();

        /// <inheritdoc/>
        public void AddPending(string name) => _preferences.Edit()!.PutBoolean(PendingPrefix + name, true)!.Apply();

        /// <inheritdoc/>
        public void ClearPending()
        {
            var editor = _preferences.Edit()!;
            foreach (string name in Pending) editor.Remove(PendingPrefix + name);
            editor.Apply();
        }
    }
}
#endif