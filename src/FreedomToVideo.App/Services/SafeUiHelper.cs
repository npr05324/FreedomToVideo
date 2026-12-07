using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace FreedomToVideo.Services;

/// <summary>
/// Retries clipboard operations against transient Windows clipboard lock contention
/// (CLIPBRD_E_CANT_OPEN) and reports failures via non-blocking logging instead of crashing.
/// </summary>
public static class SafeClipboard
{
    private const int MaxAttempts = 5;

    public static bool TrySetText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (COMException) when (attempt + 1 < MaxAttempts)
            {
                Thread.Sleep(40);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Clipboard.SetText failed: " + ex.Message);
                return false;
            }
        }
        return false;
    }

    public static bool TrySetImage(BitmapSource image)
    {
        if (image is null) return false;
        BitmapSource frozen = image;
        if (frozen.CanFreeze && !frozen.IsFrozen)
        {
            try
            {
                frozen = frozen.Clone();
                frozen.Freeze();
            }
            catch
            {
                frozen = image;
            }
        }

        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                Clipboard.SetImage(frozen);
                return true;
            }
            catch (COMException) when (attempt + 1 < MaxAttempts)
            {
                Thread.Sleep(40);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Clipboard.SetImage failed: " + ex.Message);
                return false;
            }
        }
        return false;
    }
}

/// <summary>
/// Safely opens modal child windows with validated loaded/visible owners so WPF never throws
/// InvalidOperationException when an owner is uninitialized or closing.
/// </summary>
public static class WindowHelper
{
    public static Window? ResolveValidOwner(Window? preferred = null, Window? exclude = null)
    {
        if (preferred is { IsLoaded: true, IsVisible: true } && !ReferenceEquals(preferred, exclude))
            return preferred;

        Application? app = Application.Current;
        if (app is null) return null;

        if (app.MainWindow is { IsLoaded: true, IsVisible: true } main && !ReferenceEquals(main, exclude))
            return main;

        foreach (Window win in app.Windows)
        {
            if (win is { IsLoaded: true, IsVisible: true } && !ReferenceEquals(win, exclude))
                return win;
        }
        return null;
    }

    public static bool? ShowDialogSafe(Window dialog, Window? preferredOwner = null)
    {
        try
        {
            Window? owner = ResolveValidOwner(preferredOwner, dialog);
            if (owner is not null)
                dialog.Owner = owner;
            else if (dialog.WindowStartupLocation == WindowStartupLocation.CenterOwner)
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Rect wa = SystemParameters.WorkArea;
            if (wa.Width > 320 && wa.Height > 320)
            {
                double maxW = Math.Max(420, wa.Width - 28);
                double maxH = Math.Max(360, wa.Height - 28);
                if (!double.IsNaN(dialog.Width) && dialog.Width > maxW) dialog.Width = maxW;
                if (!double.IsNaN(dialog.Height) && dialog.Height > maxH) dialog.Height = maxH;
                if (dialog.MinWidth > maxW) dialog.MinWidth = maxW;
                if (dialog.MinHeight > maxH) dialog.MinHeight = maxH;
            }

            return dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            AppLog.Error($"Dialog '{dialog.GetType().Name}' failed", ex);
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
            return null;
        }
    }
}
