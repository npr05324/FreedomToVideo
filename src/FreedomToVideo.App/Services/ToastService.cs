using System.Windows;

namespace FreedomToVideo.Services;

public enum ToastKind
{
    Info,
    Success,
    Warning,
    Error
}

public sealed class ToastMessage
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Text { get; init; } = string.Empty;
    public ToastKind Kind { get; init; } = ToastKind.Info;
    public DateTime Created { get; } = DateTime.Now;
    internal ErrorDiagnostic? Diagnostic { get; init; }
}

/// <summary>Lightweight, non-blocking toast notifications for the whole application.</summary>
public sealed class ToastService
{
    private static readonly Lazy<ToastService> Lazy = new(() => new ToastService());
    public static ToastService Instance => Lazy.Value;

    private ToastService() { }

    public event EventHandler<ToastMessage>? ToastRequested;

    public void Show(string text, ToastKind kind = ToastKind.Info)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var message = new ToastMessage
        {
            Text = text,
            Kind = kind,
            Diagnostic = kind == ToastKind.Error ? DiagnosticReportService.Notice() : null
        };
        Application? app = Application.Current;
        if (app is null) return;
        if (app.Dispatcher.CheckAccess())
            ToastRequested?.Invoke(this, message);
        else
            app.Dispatcher.BeginInvoke(new Action(() => ToastRequested?.Invoke(this, message)));
    }

    public void ShowLocalized(string key, ToastKind kind = ToastKind.Info)
        => Show(LanguageManager.Instance.Get(key), kind);

    public void ShowFormat(string key, ToastKind kind, params object?[] args)
        => Show(LanguageManager.Instance.Format(key, args), kind);
}
