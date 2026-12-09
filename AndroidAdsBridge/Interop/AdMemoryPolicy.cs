using Android.App;
using Android.Content;

namespace AndroidAdsBridge.Interop
{
    /// <summary>Applies an Android memory budget before initializing an ad SDK.</summary>
    public static class AdMemoryPolicy
    {
        /// <summary>Returns whether the device can run the ad SDK under the default memory policy.</summary>
        public static bool CanRunAds(Context context)
        {
            if (context.GetSystemService(Context.ActivityService) is not ActivityManager manager)
                return true;
            if (manager.IsLowRamDevice) return false;
            using var memory = new ActivityManager.MemoryInfo();
            manager.GetMemoryInfo(memory);
            // The ad SDK exhausted a 256 MiB Java heap on a 4 GB-class device.
            return manager.MemoryClass > 256 || memory.TotalMem >= 4L * 1024 * 1024 * 1024;
        }
    }
}
