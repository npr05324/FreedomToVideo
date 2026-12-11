using System.IO;
using System.Windows;

namespace FreedomToVideo.Services;

public sealed record OpsecWipeSummary(
    int CacheEntriesRemoved,
    int TempEntriesRemoved,
    int BookmarkFilesRemoved,
    int LogFilesCleared);

/// <summary>
/// Cleans orphaned temporary decoded frames/audio and provides a 1-click OPSEC trace wipe
/// for air-gapped or sensitive forensic workstation hygiene.
/// </summary>
public static class OpsecCleanupService
{
    public static Task<int> CleanupOrphanedTempArtifactsAsync(TimeSpan minAge)
    {
        return Task.Run(() => PurgeTempArtifacts(minAge));
    }

    private static int PurgeTempArtifacts(TimeSpan minAge)
    {
        int removed = 0;
        try
        {
            string temp = Path.GetTempPath();
            if (!Directory.Exists(temp)) return 0;
            DateTime cutoff = DateTime.UtcNow - minAge;

            foreach (string dir in Directory.GetDirectories(temp, "ftv-seq-*"))
            {
                try
                {
                    if (minAge > TimeSpan.Zero && Directory.GetLastWriteTimeUtc(dir) >= cutoff) continue;
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
                catch { /* in use */ }
            }

            foreach (string file in Directory.GetFiles(temp, "ftv-aud-*"))
            {
                try
                {
                    if (minAge > TimeSpan.Zero && File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                    File.Delete(file);
                    removed++;
                }
                catch { /* in use */ }
            }
        }
        catch
        {
            // best effort
        }
        return removed;
    }

    public static OpsecWipeSummary WipeAllSessionTraces(SettingsService settings, bool includeBookmarks = false)
    {
        int cacheRemoved = 0;
        int tempRemoved = PurgeTempArtifacts(TimeSpan.Zero);
        int bmRemoved = 0;
        int logCleared = 0;

        try
        {
            if (Directory.Exists(AppPaths.CacheDirectory))
            {
                foreach (string d in Directory.GetDirectories(AppPaths.CacheDirectory))
                {
                    try { Directory.Delete(d, recursive: true); cacheRemoved++; } catch { /* locked by current video */ }
                }
                foreach (string f in Directory.GetFiles(AppPaths.CacheDirectory))
                {
                    try { File.Delete(f); cacheRemoved++; } catch { /* locked */ }
                }
            }
        }
        catch { /* ignore */ }

        if (includeBookmarks && Directory.Exists(AppPaths.AnnotationsDirectory))
        {
            foreach (string f in Directory.GetFiles(AppPaths.AnnotationsDirectory, "bm_*.json"))
            {
                try { File.Delete(f); bmRemoved++; } catch { /* ignore */ }
            }
            // "맞음/틀림" judgements on AI review points reference video paths, so they go with the bookmarks.
            try { if (File.Exists(ReviewFeedbackService.FilePath)) { File.Delete(ReviewFeedbackService.FilePath); bmRemoved++; } } catch { /* ignore */ }
        }

        try
        {
            if (Directory.Exists(AppPaths.LogDirectory))
            {
                foreach (string f in Directory.GetFiles(AppPaths.LogDirectory, "*.old"))
                {
                    try { File.Delete(f); logCleared++; } catch { /* ignore */ }
                }
                string activeLog = Path.Combine(AppPaths.LogDirectory, "freedomtovideo.log");
                if (File.Exists(activeLog))
                {
                    try
                    {
                        File.WriteAllText(activeLog, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}] [INFO] OPSEC trace wipe performed.{Environment.NewLine}");
                        logCleared++;
                    }
                    catch { /* ignore */ }
                }
            }
        }
        catch { /* ignore */ }

        try
        {
            settings.Current.RecentFiles.Clear();
            settings.Current.LastDirectory = string.Empty;
            settings.Save();
        }
        catch { /* ignore */ }

        try { Clipboard.Clear(); } catch { /* ignore */ }

        return new OpsecWipeSummary(cacheRemoved, tempRemoved, bmRemoved, logCleared);
    }
}
