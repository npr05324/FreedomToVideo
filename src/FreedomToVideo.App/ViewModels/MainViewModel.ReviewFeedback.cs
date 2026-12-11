using FreedomToVideo.Forensics;
using FreedomToVideo.Services;

namespace FreedomToVideo.ViewModels;

/// <summary>
/// "맞음/틀림" judgements on AI review points. Each judgement is stored locally (see <see cref="ReviewFeedbackService"/>)
/// so ordinary reviewing gradually builds a real evaluation set for tuning the scan — no extra work for the user.
/// </summary>
public sealed partial class MainViewModel
{
    private (string Path, int Ordinal, long OffsetMs) _feedbackSource = (string.Empty, 0, 0);
    private Dictionary<(string Kind, long AnchorMs), ReviewVerdict> _feedbackVerdicts = new();
    private RelayCommand? _markReviewCorrectCommand;
    private RelayCommand? _markReviewWrongCommand;

    public RelayCommand MarkReviewCorrectCommand =>
        _markReviewCorrectCommand ??= new RelayCommand(() => MarkSelectedReview(ReviewVerdict.Correct), () => HasSelectedAutoViolation);

    public RelayCommand MarkReviewWrongCommand =>
        _markReviewWrongCommand ??= new RelayCommand(() => MarkSelectedReview(ReviewVerdict.Wrong), () => HasSelectedAutoViolation);

    /// <summary>Saved judgement of the selected review point, e.g. "내 판단: 맞음 (저장됨)"; empty when none.</summary>
    public string SelectedReviewVerdictText
    {
        get
        {
            if (SelectedAutoViolation is not { } ev || !_feedbackVerdicts.TryGetValue(FeedbackKey(ev), out ReviewVerdict v))
                return string.Empty;
            return v == ReviewVerdict.Correct
                ? LanguageManager.Pick("내 판단: 맞음 (이 PC에만 저장됨)", "My judgement: correct (saved on this PC only)")
                : LanguageManager.Pick("내 판단: 틀림 (이 PC에만 저장됨)", "My judgement: wrong (saved on this PC only)");
        }
    }

    private (string Kind, long AnchorMs) FeedbackKey(AutoViolationEvent ev) => (ev.Kind.ToString(), ev.AnchorMs + _feedbackSource.OffsetMs);

    internal void MarkSelectedReview(ReviewVerdict verdict)
    {
        if (SelectedAutoViolation is not { } ev || string.IsNullOrWhiteSpace(_feedbackSource.Path)) return;
        // Store file times (timeline time + channel offset) so the entry matches a rescan of the same file.
        var fileTimes = new AutoViolationEvent
        {
            Kind = ev.Kind,
            Subject = ev.Subject,
            StartMs = ev.StartMs + _feedbackSource.OffsetMs,
            EndMs = ev.EndMs + _feedbackSource.OffsetMs,
            AnchorMs = ev.AnchorMs + _feedbackSource.OffsetMs,
            Confidence = ev.Confidence
        };
        try
        {
            ReviewFeedbackService.Record(_feedbackSource.Path, fileTimes, verdict, _feedbackSource.Ordinal);
            _feedbackVerdicts[FeedbackKey(ev)] = verdict;
            OnPropertyChanged(nameof(SelectedReviewVerdictText));
            ToastService.Instance.Show(verdict == ReviewVerdict.Correct
                ? LanguageManager.Pick("'맞음'으로 기록했습니다. AI 정확도 개선용으로 이 PC에만 저장됩니다.", "Recorded as correct. Saved on this PC only, to improve AI accuracy.")
                : LanguageManager.Pick("'틀림'으로 기록했습니다. AI 정확도 개선용으로 이 PC에만 저장됩니다.", "Recorded as wrong. Saved on this PC only, to improve AI accuracy."),
                ToastKind.Success);
            NavigateToNextUnjudged();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Review feedback could not be saved: " + ex.Message);
            ToastService.Instance.Show(LanguageManager.Pick("판단을 저장하지 못했습니다.", "Could not save the judgement."), ToastKind.Error);
        }
    }

    /// <summary>After a judgement, move on to the next review point that has none yet (keeps reviewing to one click each).</summary>
    private void NavigateToNextUnjudged()
    {
        if (SelectedAutoViolation is not { } current) return;
        var list = FilteredAutoViolationEvents;
        int start = IndexOf(list, current);
        for (int i = 1; i <= list.Count; i++)
        {
            AutoViolationEvent next = list[(start + i) % list.Count];
            if (!_feedbackVerdicts.ContainsKey(FeedbackKey(next)))
            {
                SelectedAutoViolation = next;
                return;
            }
        }
    }

    private void OnSelectedReviewChangedForFeedback()
    {
        OnPropertyChanged(nameof(SelectedReviewVerdictText));
        _markReviewCorrectCommand?.RaiseCanExecuteChanged();
        _markReviewWrongCommand?.RaiseCanExecuteChanged();
    }
}
