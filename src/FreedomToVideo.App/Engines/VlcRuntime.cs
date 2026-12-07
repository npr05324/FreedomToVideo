using System.Threading;
using FreedomToVideo.Services;
using LibVLCSharp.Shared;

namespace FreedomToVideo.Engines;

/// <summary>
/// One process-wide LibVLC instance. Creating LibVLC scans the plugin tree (several seconds
/// on slower machines), so it is created once and pre-warmed in the background while the
/// shell is loading. Media players remain per-engine.
/// </summary>
internal static class VlcRuntime
{
    private static readonly string[] Options =
    {
        "--avi-index=2",
        "--avcodec-hw=any",
        "--no-osd",
        "--no-video-title-show",
        "--no-snapshot-preview",
        "--no-sub-autodetect-file",
        "--quiet",
        "--file-caching=300",
        // A stale or unwritable plugin cache can block libvlc_new for minutes on offline PCs.
        "--no-plugins-cache",
        "--ignore-config",
        "--no-lua",
        "--no-media-library",
        "--no-metadata-network-access",
        "--no-auto-preparse"
    };

    private static readonly object InitLock = new();
    private static LibVLC? _instance;

    public static LibVLC Instance
    {
        get
        {
            if (_instance is not null) return _instance;
            lock (InitLock)
            {
                return _instance ??= new LibVLC(enableDebugLogs: false, options: Options);
            }
        }
    }

    public static Task WarmupAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                _ = Instance;
                AppLog.Info("VLC runtime pre-warmed");
            }
            catch (Exception ex)
            {
                AppLog.Error("VLC runtime warmup failed", ex);
            }
        });
    }
}
