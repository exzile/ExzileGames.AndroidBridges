namespace AndroidAppUpdateBridge.Interop;

/// <summary>Call from the UI context. The host decides when to offer or accept a restart.</summary>
public sealed class FlexibleUpdateSession(IAppUpdateBridge bridge)
{
    public async Task<bool> CheckAsync(Func<bool> canStart, Action ready)
    {
        var info = await bridge.CheckForUpdateAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if (info.Message != null) throw new InvalidOperationException(info.Message);
        if (info.IsDownloaded) { ready(); return true; }
        if (!canStart()) return false;
        if (info.Availability != UpdateAvailability.UpdateAvailable || !info.FlexibleAllowed) return true;

        bool notified = false;
        var progress = new Progress<FlexibleUpdateProgress>(p =>
        {
            if (!p.IsDownloaded || notified) return;
            notified = true;
            ready();
        });
        var result = await bridge.StartFlexibleUpdateAsync(progress);
        if (!result.Success && !result.Cancelled) throw new InvalidOperationException(result.Message);
        return true;
    }

    public async Task CompleteAsync(Func<bool> canRestart, Func<Task>? save = null)
    {
        if (!canRestart()) return;
        if (save != null) await save();
        if (canRestart()) bridge.CompleteFlexibleUpdate();
    }
}
