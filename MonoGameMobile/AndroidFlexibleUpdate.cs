#nullable enable
using System;
using System.Threading.Tasks;
using Android.App;
using AndroidAppUpdateBridge.Interop;

namespace ExzileGames.MonoGame.Mobile;

/// <summary>
/// Google Play in-app updates: a newer version downloads in the background, then the player is asked to
/// restart once the game has saved. Opt in with ExzileFlexibleUpdate=true and a reference to
/// ExzileGames.AndroidAppUpdateBridge; <paramref name="gameName"/> appears in the restart prompt.
/// </summary>
internal sealed class AndroidFlexibleUpdate(Activity activity, string gameName, Func<Task> saveGame)
{
    const string Tag = "ExzileUpdates";
    readonly FlexibleUpdateSession updates = new(new AndroidAppUpdateBridgeImpl(activity));
    bool started, downloaded, offered;

    bool Alive => !activity.IsFinishing && !activity.IsDestroyed;

    /// <summary>Checks for an update once; safe to call more than once.</summary>
    public void Start()
    {
        if (started) return;
        started = true;
        _ = Check();
    }

    void Offer(bool saveFailed = false)
    {
        if (!downloaded || offered || !Alive) return;
        offered = true;
        using var prompt = new AlertDialog.Builder(activity);
        prompt.SetTitle(saveFailed ? "Save incomplete" : "Update ready")!
            .SetMessage(saveFailed ? "Progress could not be saved. Try saving again before restarting?"
                : $"Restart {gameName} to install the update?")!
            .SetNegativeButton("Later", (_, _) => { })!
            .SetPositiveButton(saveFailed ? "Retry" : "Restart", async (_, _) =>
            {
                try { await updates.CompleteAsync(() => Alive, () => saveGame().WaitAsync(TimeSpan.FromSeconds(5))); }
                catch (Exception ex)
                {
                    Android.Util.Log.Warn(Tag, ex.GetType().Name);
                    if (Alive)
                    {
                        offered = false;
                        Offer(saveFailed: true);
                    }
                }
            })!.Show();
    }

    async Task Check()
    {
        try
        {
            if (!await updates.CheckAsync(() => Alive, () => { downloaded = true; Offer(); }))
                started = false;
        }
        catch (Exception ex) { Android.Util.Log.Warn(Tag, ex.GetType().Name); }
    }
}
