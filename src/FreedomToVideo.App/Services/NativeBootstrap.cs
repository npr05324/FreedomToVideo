using System.IO;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;

namespace FreedomToVideo.Services;

/// <summary>
/// Prepares the native search paths for MediaInfo and LibVLC. Everything is loaded from the
/// application directory; the application never contacts the network.
/// </summary>
public static class NativeBootstrap
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string pathName);

    private static bool _initialized;
    private static readonly object Sync = new();

    public static bool VlcAvailable { get; private set; }
    public static bool MediaInfoAvailable { get; private set; }
    public static bool AudioAvailable { get; private set; }
    public static bool FfmpegAvailable { get; private set; }
    public static bool PrecisionEngineAvailable { get; private set; }
    public static bool PlateDetectorModelAvailable { get; private set; }
    public static bool SuperResModelAvailable { get; private set; }
    public static bool OnnxRuntimeAvailable { get; private set; }
    public static string? LastError { get; private set; }

    public static void Initialize()
    {
        lock (Sync)
        {
            if (_initialized) return;
            _initialized = true;

            AppPaths.EnsureDirectories();

            try
            {
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    // Do NOT call SetDefaultDllDirectories here. Once it is in effect,
                    // LoadLibraryEx(relativeName, LOAD_WITH_ALTERED_SEARCH_PATH) fails with
                    // ERROR_INVALID_PARAMETER, and that is exactly how .NET's
                    // NativeLibrary.Load("xaudio2_9.dll") probes. The result was a broken
                    // XAudio2 -> Flyleaf audio initialisation failure -> Pause/Stop/Close
                    // waiting forever on a dead audio thread (the application froze).
                    // The process PATH gives the bundled folders the same visibility
                    // without changing the loader's rules for system libraries.
                    PrependToProcessPath(AppPaths.FfmpegDirectory, AppPaths.MediaInfoDirectory);
                    SetDllDirectory(AppPaths.MediaInfoDirectory);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Native DLL directory setup failed: " + ex.Message);
            }

            AudioAvailable = ProbeAudio();
            MediaInfoAvailable = ProbeMediaInfo();
            FfmpegAvailable = AppPaths.FindFfmpeg() is not null && AppPaths.FindFfprobe() is not null;
            PrecisionEngineAvailable = FfmpegAvailable && HasFfmpegAvCodec();
            VlcAvailable = File.Exists(AppPaths.VlcLibrary);

            if (VlcAvailable)
            {
                try
                {
                    Core.Initialize(AppPaths.VlcDirectory);
                    AppLog.Info("LibVLC initialized from " + AppPaths.VlcDirectory);
                }
                catch (Exception ex)
                {
                    VlcAvailable = false;
                    LastError = ex.Message;
                    AppLog.Error("LibVLC initialization failed", ex);
                }
            }

            AppLog.Info($"Native status: precision={PrecisionEngineAvailable}, vlc={VlcAvailable}, " +
                        $"ffmpeg={FfmpegAvailable}, mediainfo={MediaInfoAvailable}, audio={AudioAvailable}, " +
                        $"arch={AppPaths.ArchitectureFolder}");
            PlateDetectorModelAvailable = File.Exists(AppPaths.PlateDetectorModelPath);
            SuperResModelAvailable = File.Exists(AppPaths.SuperResModelPath);
            OnnxRuntimeAvailable = ProbeOnnxRuntime();
            AppLog.Info($"Offline AI status: onnx={OnnxRuntimeAvailable}, plateModel={PlateDetectorModelAvailable}, srModel={SuperResModelAvailable}");
        }
    }

    private static void PrependToProcessPath(params string[] directories)
    {
        string current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var existing = new HashSet<string>(
            current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);
        string prefix = string.Join(Path.PathSeparator,
            directories.Where(d => Directory.Exists(d) && !existing.Contains(d)));
        if (prefix.Length == 0) return;
        Environment.SetEnvironmentVariable("PATH", prefix + Path.PathSeparator + current);
    }

    /// <summary>
    /// Checks that XAudio2 can be created and that an output device accepts a mastering
    /// voice. When this fails (missing runtime, no playback device, audio service off)
    /// the precision engine must run video-only: FlyleafLib otherwise blocks forever in
    /// Pause/Stop while it waits for an audio thread that never started properly.
    /// </summary>
    private static bool ProbeAudio()
    {
        try
        {
            using var xaudio = Vortice.XAudio2.XAudio2.XAudio2Create();
            using var voice = xaudio.CreateMasteringVoice();
            return true;
        }
        catch (Exception ex)
        {
            Exception root = ex.GetBaseException();
            AppLog.Warn($"Audio output unavailable; precision engine will play video only: " +
                        $"{root.GetType().Name}: {root.Message}");
            return false;
        }
    }

    private static bool HasFfmpegAvCodec()
    {
        try
        {
            if (!Directory.Exists(AppPaths.FfmpegDirectory)) return false;
            // Flyleaf 3.11.13 is built against FFmpeg 9 (avcodec-63). An x86 folder that only
            // contains FFmpeg 6 (used for remuxing) must not be reported as usable for Engine A.
            return File.Exists(Path.Combine(AppPaths.FfmpegDirectory, "avcodec-63.dll"));
        }
        catch
        {
            return false;
        }
    }

    private static bool ProbeMediaInfo()
    {
        try
        {
            string library = Path.Combine(AppPaths.MediaInfoDirectory, "libmediainfo.dll");
            if (!File.Exists(library)) return false;
            IntPtr handle = NativeLibrary.Load(library);
            if (handle == IntPtr.Zero) return false;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("MediaInfo native load failed: " + ex.Message);
            return false;
        }
    }

    private static bool ProbeOnnxRuntime()
    {
        try
        {
            return Type.GetType("Microsoft.ML.OnnxRuntime.InferenceSession, Microsoft.ML.OnnxRuntime") is not null;
        }
        catch
        {
            return false;
        }
    }
}
