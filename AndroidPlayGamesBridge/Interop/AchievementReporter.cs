namespace AndroidPlayGamesBridge.Interop;

/// <summary>Serializes overlapping submissions and retries unconfirmed unlocks on the next report.</summary>
public sealed class AchievementReporter(IPlayGamesBridge bridge)
{
    readonly SemaphoreSlim gate = new(1);
    readonly HashSet<string> confirmed = new(StringComparer.Ordinal);
    string? playerId;

    public async Task<bool> ReportAsync(IEnumerable<string> earned, Func<string, string?> resolve,
        Action<string, string?>? onFailure = null)
    {
        var ids = earned.Select(resolve).OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray();
        if (ids.Length == 0) return true;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var player = await bridge.GetCurrentPlayerAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (!player.Success || string.IsNullOrEmpty(player.PlayerId)) return false;
            if (playerId != player.PlayerId) { confirmed.Clear(); playerId = player.PlayerId; }
            bool success = true;
            foreach (var id in ids)
            {
                if (confirmed.Contains(id)) continue;
                try
                {
                    var result = await bridge.UnlockAchievementAsync(id).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    if (result.Success) { confirmed.Add(id); continue; }
                    onFailure?.Invoke(id, result.Message);
                }
                catch (TimeoutException ex) { onFailure?.Invoke(id, ex.Message); }
                success = false;
            }
            return success;
        }
        finally { gate.Release(); }
    }
}
