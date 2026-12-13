using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace FreedomToVideo.Services;

/// <summary>
/// Resolves every path used by the application. The application is fully offline:
/// all codecs, engines and native libraries are deployed next to the executable.
/// </summary>
public static class AppPaths
{
    public const string ApplicationName = "FreedomToVideo";
    public const string ProductName = "영상에 자유를";
    public static string Version { get; } = typeof(AppPaths).Assembly.GetName().Version!.ToString(3);
    public const string AuthorName = "김현우";
    public const string AuthorEmail = "npr05324@police.go.kr";
    public const string AuthorOrganization = "경찰청 경기남부경찰청 분당경찰서";

    public static string BaseDirectory => AppContext.BaseDirectory;

    public static string ArchitectureFolder => Environment.Is64BitProcess ? "x64" : "x86";

    public static string NativeRoot => Path.Combine(BaseDirectory, "runtime", "native", ArchitectureFolder);

    public static string FfmpegDirectory => Path.Combine(NativeRoot, "ffmpeg");

    public static string FfmpegExe => Path.Combine(FfmpegDirectory, "ffmpeg.exe");

    public static string FfprobeExe => Path.Combine(FfmpegDirectory, "ffprobe.exe");

    public static string VlcDirectory => Path.Combine(NativeRoot, "libvlc");

    public static string VlcLibrary => Path.Combine(VlcDirectory, "libvlc.dll");

    public static string MediaInfoDirectory => Path.Combine(NativeRoot, "mediainfo");

    public static string ModelsDirectory
    {
        get
        {
            string bundled = Path.Combine(BaseDirectory, "runtime", "models");
            if (Directory.Exists(bundled)) return bundled;

            string? current = BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(current); depth++)
            {
                string dev = Path.Combine(current, "third_party", "native", "models");
                if (Directory.Exists(dev)) return dev;
                current = Path.GetDirectoryName(current);
            }
            return bundled;
        }
    }

    public static string PlateDetectorModelPath => Path.Combine(ModelsDirectory, "yolo-v9-t-512-license-plates-end2end.onnx");

    public static string SuperResModelPath => Path.Combine(ModelsDirectory, "realesr_general_x4v3.onnx");

    public static string PlateOcrModelPath => Path.Combine(ModelsDirectory, "korean_ppocrv5_mobile_rec.onnx");

    public static string PlateOcrDictPath => Path.Combine(ModelsDirectory, "korean_ppocrv5_dict.txt");

    public static string RoadObjectDetectorModelPath => Path.Combine(ModelsDirectory, "yolox_nano.onnx");

    /// <summary>
    /// Korean-road model (YOLOX-Tiny fine-tuned on AI Hub 188 signal/road data, 15 classes).
    /// Looked up in FTV_KR_ROAD_MODEL, %LOCALAPPDATA%\FreedomToVideo\Models, and finally the bundled runtime\models folder.
    /// </summary>
    public static string KoreanRoadModelPath => OptionalUserModelPath("FTV_KR_ROAD_MODEL", "ftv_kr_road.onnx");

    /// <summary>AI Hub 196/197 road-marking segmentation model (lanes, stop line, crosswalk).</summary>
    /// The scene model always runs on the CPU; on low-core PCs (or CPU-only mode) the bundled INT8 build is used when
    /// present (about 40% faster, slightly lower accuracy). Env/user overrides always win.
    public static string KoreanRoadSceneModelPath
    {
        get
        {
            string path = OptionalUserModelPath("FTV_KR_ROAD_SCENE_MODEL", "ftv_kr_road_scene.onnx");
            if (!string.Equals(path, Path.Combine(ModelsDirectory, "ftv_kr_road_scene.onnx"), StringComparison.OrdinalIgnoreCase))
                return path;
            string int8 = Path.Combine(ModelsDirectory, "ftv_kr_road_scene_int8.onnx");
            return PreferLightModels && File.Exists(int8) ? int8 : path;
        }
    }

    /// <summary>True on PCs where CPU inference time dominates: 8 or fewer logical cores, or CPU-only AI mode.</summary>
    internal static bool PreferLightModels =>
        Environment.ProcessorCount <= 8 ||
        FreedomToVideo.AI.AiAcceleratorService.Instance.Mode == FreedomToVideo.AI.AiAccelerationMode.CpuOnly;

    /// <summary>AI Hub 178/179 static road debris / obstacle detector.</summary>
    public static string KoreanRoadDebrisModelPath => OptionalUserModelPath("FTV_KR_ROAD_DEBRIS_MODEL", "ftv_kr_road_debris.onnx");

    /// <summary>AI Hub 654 road-landmark detector (school zone, no-lane-change, U-turn, crosswalk, stop line).</summary>
    public static string KoreanRoadLandmarkModelPath => OptionalUserModelPath("FTV_KR_ROAD_LANDMARK_MODEL", "ftv_kr_road_landmark.onnx");

    /// <summary>AI Hub 530 cargo hazard / unsecured-load truck detector.</summary>
    public static string KoreanCargoHazardModelPath => OptionalUserModelPath("FTV_KR_CARGO_HAZARD_MODEL", "ftv_kr_cargo_hazard.onnx");

    private static string OptionalUserModelPath(string envVarName, string fileName)
    {
        string? overridePath = Environment.GetEnvironmentVariable(envVarName);
        if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath;

        string userPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ApplicationName,
            "Models",
            fileName);
        if (File.Exists(userPath)) return userPath;

        return Path.Combine(ModelsDirectory, fileName);
    }

    public static string FaceDetectorModelPath => Path.Combine(ModelsDirectory, "face_detection_yunet_2023mar.onnx");

    public static string CacheDirectory
    {
        get
        {
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ApplicationName,
                "Cache");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string AnnotationsDirectory
    {
        get
        {
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ApplicationName,
                "Annotations");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    private static readonly object LogDirectorySync = new();
    private static string? _logDirectory;
    private static string? _cachedFfmpeg;
    private static string? _cachedFfprobe;

    /// <summary>
    /// Primary log location is the portable/install folder: &lt;app&gt;\logs.
    /// Program Files is not writable for standard users, so the installer grants
    /// Modify on only this subfolder. If that is unavailable (portable read-only
    /// media, ACL corruption), fall back to %LOCALAPPDATA%\FreedomToVideo\Logs.
    /// </summary>
    public static string LogDirectory
    {
        get
        {
            if (_logDirectory is not null) return _logDirectory;
            lock (LogDirectorySync)
            {
                if (_logDirectory is not null) return _logDirectory;

                string primary = Path.Combine(BaseDirectory, "logs");
                if (TryEnsureWritableDirectory(primary))
                {
                    _logDirectory = primary;
                    return primary;
                }

                string fallback = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    ApplicationName,
                    "Logs");
                try
                {
                    Directory.CreateDirectory(fallback);
                    _logDirectory = fallback;
                }
                catch
                {
                    string temp = Path.Combine(Path.GetTempPath(), ApplicationName + "-Logs");
                    Directory.CreateDirectory(temp);
                    _logDirectory = temp;
                }
                return _logDirectory;
            }
        }
    }

    private static bool TryEnsureWritableDirectory(string path)
    {
        string probe = Path.Combine(path, ".write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            try { File.Delete(probe); } catch { /* ignore */ }
            return false;
        }
    }

    public static string DataDirectory
    {
        get
        {
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                ApplicationName);
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    private static string? _captureDirectory;

    public static string DefaultCaptureDirectory
    {
        get
        {
            if (_captureDirectory is not null && TryEnsureWritableDirectory(_captureDirectory))
                return _captureDirectory;

            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            string[] candidates =
            {
                string.IsNullOrWhiteSpace(pictures)
                    ? string.Empty
                    : Path.Combine(pictures, "영상에 자유를", "Captures"),
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    ApplicationName,
                    "Captures"),
                Path.Combine(Path.GetTempPath(), ApplicationName + "-Captures")
            };

            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                if (TryEnsureWritableDirectory(candidate))
                {
                    _captureDirectory = candidate;
                    return candidate;
                }
            }

            string fallback = Path.Combine(Path.GetTempPath(), ApplicationName + "-Captures");
            _captureDirectory = fallback;
            return fallback;
        }
    }

    public static string LicenseFile => Path.Combine(BaseDirectory, "licenses", "GPL-3.0.txt");

    public static string ThirdPartyNoticesFile => Path.Combine(BaseDirectory, "licenses", "THIRD-PARTY-NOTICES.md");

    public static string SbomPdfFile
    {
        get
        {
            string[] candidates =
            {
                Path.Combine(BaseDirectory, "SBOM_Report_영상에자유를.pdf"),
                Path.Combine(BaseDirectory, "sbom", "SBOM_Report_영상에자유를.pdf"),
                Path.Combine(BaseDirectory, "..", "sbom", "SBOM_Report_영상에자유를.pdf")
            };
            foreach (string candidate in candidates)
            {
                string full = Path.GetFullPath(candidate);
                if (File.Exists(full)) return full;
            }
            return Path.GetFullPath(candidates[0]);
        }
    }

    /// <summary>
    /// Locates FFmpeg. In development builds the third_party folder is consulted as a fallback.
    /// No network access is ever attempted.
    /// </summary>
    public static string? FindFfmpeg()
    {
        if (_cachedFfmpeg is not null && File.Exists(_cachedFfmpeg)) return _cachedFfmpeg;
        foreach (string candidate in EnumerateToolCandidates("ffmpeg.exe"))
        {
            if (File.Exists(candidate))
            {
                _cachedFfmpeg = candidate;
                return candidate;
            }
        }
        return null;
    }

    public static string? FindFfprobe()
    {
        if (_cachedFfprobe is not null && File.Exists(_cachedFfprobe)) return _cachedFfprobe;
        foreach (string candidate in EnumerateToolCandidates("ffprobe.exe"))
        {
            if (File.Exists(candidate))
            {
                _cachedFfprobe = candidate;
                return candidate;
            }
        }
        return null;
    }

    private static IEnumerable<string> EnumerateToolCandidates(string exeName)
    {
        yield return Path.Combine(FfmpegDirectory, exeName);
        yield return Path.Combine(NativeRoot, exeName);
        yield return Path.Combine(BaseDirectory, exeName);

        string? current = BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(current); depth++)
        {
            yield return Path.Combine(current, "third_party", "native", ArchitectureFolder, "ffmpeg", exeName);
            yield return Path.Combine(current, "third_party", "native", ArchitectureFolder, exeName);
            current = Path.GetDirectoryName(current);
        }

        string? path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim('"'), exeName);
                if (File.Exists(candidate)) yield return candidate;
            }
        }
    }

    public static bool IsWindows10OrLater => Environment.OSVersion.Platform == PlatformID.Win32NT && Environment.OSVersion.Version.Major >= 10;

    public static string OsDescription
    {
        get
        {
            try
            {
                return $"{RuntimeInformation.OSDescription} (Build {Environment.OSVersion.Version.Build})";
            }
            catch
            {
                return Environment.OSVersion.VersionString;
            }
        }
    }

    public static string ProcessArchitecture => Environment.Is64BitProcess ? "64-bit (x64)" : "32-bit (x86)";

    public static void EnsureDirectories()
    {
        _ = CacheDirectory;
        _ = AnnotationsDirectory;
        _ = LogDirectory;
        _ = DataDirectory;
        _ = DefaultCaptureDirectory;
    }

    public static Task CleanupOldCacheAsync(TimeSpan maxAge, long maxBytes)
    {
        return Task.Run(() =>
        {
            try
            {
                string cacheRoot = CacheDirectory;
                if (!Directory.Exists(cacheRoot)) return;
                DateTime cutoff = DateTime.UtcNow - maxAge;
                var dirs = new DirectoryInfo(cacheRoot).GetDirectories()
                    .Select(d => new
                    {
                        Dir = d,
                        LastWriteUtc = d.LastWriteTimeUtc,
                        Size = ComputeDirectorySize(d)
                    })
                    .OrderBy(x => x.LastWriteUtc)
                    .ToList();

                long totalSize = dirs.Sum(x => x.Size);
                foreach (var entry in dirs)
                {
                    if (entry.LastWriteUtc >= cutoff && totalSize <= maxBytes) continue;
                    try
                    {
                        entry.Dir.Delete(recursive: true);
                        totalSize -= entry.Size;
                        AppLog.Info($"Cache cleanup: removed '{entry.Dir.Name}' ({entry.Size:N0} bytes)");
                    }
                    catch
                    {
                        // Directory may still be held open by another instance.
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Cache cleanup failed: " + ex.Message);
            }
        });
    }

    private static long ComputeDirectorySize(DirectoryInfo dir)
    {
        try
        {
            return dir.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }

    public static bool IsSafeLocalFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            return false;
        if (trimmed.Contains("://", StringComparison.Ordinal))
            return false;
        try
        {
            string full = Path.GetFullPath(trimmed);
            if (!Path.IsPathRooted(full)) return false;
            return full.Length >= 3 && full[1] == ':' && (full[2] == '\\' || full[2] == '/');
        }
        catch
        {
            return false;
        }
    }

    public static string ToSafeLocalFileInput(string path)
    {
        if (!IsSafeLocalFilePath(path))
            throw new InvalidOperationException(LanguageManager.Pick($"차단된 비로컬/네트워크 경로입니다: {path}", $"Network or non-local paths are blocked: {path}"));
        return Path.GetFullPath(path);
    }

    public static void EnsureNotOverwritingSource(string outputPath, params string?[] sourcePaths)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return;
        string dstFull = Path.GetFullPath(outputPath);
        foreach (string? src in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            string srcFull = Path.GetFullPath(src);
            if (string.Equals(dstFull, srcFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(LanguageManager.Pick("원본 증거 파일과 동일한 경로로 덮어쓸 수 없습니다. 다른 파일 이름을 지정해 주세요.", "You can't overwrite the original evidence file. Choose a different file name."));
        }
    }

    public static void OpenInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add($"/select,{Path.GetFullPath(path)}");
                Process.Start(psi);
            }
            else if (Directory.Exists(path))
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add(Path.GetFullPath(path));
                Process.Start(psi);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("OpenInExplorer failed: " + ex.Message);
        }
    }
}
