using System.Diagnostics;
using System.Windows;
using System.Windows.Automation.Peers;
using FreedomToVideo.Services;

namespace FreedomToVideo.Views;

public partial class DiagnosticReportWindow : Window
{
    internal DiagnosticReportWindow(ErrorDiagnostic? diagnostic)
    {
        InitializeComponent();
        RecipientText.Text = LanguageManager.Instance.Format("L.ReportRecipient", DiagnosticReportService.Recipient);
        DiagnosticPreview.Text = DiagnosticReportService.Render(diagnostic);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ThemeService.ApplyWindowChrome(this);
        NoticeScroll.Focus();
    }

    private void OpenDraft_Click(object sender, RoutedEventArgs e)
    {
        if (NoticeConfirmed.IsChecked != true) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = DiagnosticReportService.DraftUri(DiagnosticPreview.Text).AbsoluteUri,
                UseShellExecute = true
            });
            SetActionStatus("L.ReportDraftOpened");
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not open the diagnostic email draft.", ex);
            SetActionStatus("L.ReportDraftFailed");
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e) =>
        SetActionStatus(SafeClipboard.TrySetText(DiagnosticPreview.Text) ? "L.ReportCopied" : "L.ClipboardBusy");

    private void SetActionStatus(string resource)
    {
        ActionStatus.Text = LanguageManager.Instance.Get(resource);
        UIElementAutomationPeer.CreatePeerForElement(ActionStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
