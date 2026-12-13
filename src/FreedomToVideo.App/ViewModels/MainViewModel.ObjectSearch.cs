using FreedomToVideo.Forensics;
using FreedomToVideo.Services;

namespace FreedomToVideo.ViewModels;

/// <summary>
/// Object search over the timeline scan's object index: Korean/English autocomplete of objects that really
/// appear in the video, then a list of their appearances that seeks the timeline when selected.
/// </summary>
public sealed partial class MainViewModel
{
    private IReadOnlyList<ObjectSuggestion> _allObjectSuggestions = Array.Empty<ObjectSuggestion>();
    private IReadOnlyList<ObjectSuggestion> _objectSuggestions = Array.Empty<ObjectSuggestion>();
    private IReadOnlyList<ObjectOccurrence> _objectSearchResults = Array.Empty<ObjectOccurrence>();
    private ObjectSuggestion? _selectedObjectSuggestion;
    private ObjectOccurrence? _selectedObjectOccurrence;
    private string _objectSearchText = string.Empty;

    public bool HasObjectIndex => _allObjectSuggestions.Count > 0;

    public string ObjectSearchText
    {
        get => _objectSearchText;
        set
        {
            if (!Set(ref _objectSearchText, value ?? string.Empty)) return;
            ObjectSuggestions = ObjectSearchService.Suggest(_allObjectSuggestions, _objectSearchText);
        }
    }

    public IReadOnlyList<ObjectSuggestion> ObjectSuggestions
    {
        get => _objectSuggestions;
        private set
        {
            _objectSuggestions = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasObjectSuggestions));
        }
    }

    public bool HasObjectSuggestions => _objectSuggestions.Count > 0;

    public string ObjectSearchPlaceholder => HasObjectIndex
        ? LanguageManager.Pick("개체 검색 (예: 트럭, 빨간 차, ㅂㅎㅈ, red car)", "Search objects (e.g. truck, red car, person)")
        : LanguageManager.Pick("타임라인 분석 후 개체를 검색할 수 있습니다", "Run the timeline analysis to search objects");

    public ObjectSuggestion? SelectedObjectSuggestion
    {
        get => _selectedObjectSuggestion;
        private set
        {
            if (!Set(ref _selectedObjectSuggestion, value)) return;
            ObjectSearchResults = value?.Occurrences ?? Array.Empty<ObjectOccurrence>();
            OnPropertyChanged(nameof(ObjectSearchResultTitle));
        }
    }

    public string ObjectSearchResultTitle => _selectedObjectSuggestion is { } s
        ? LanguageManager.Pick($"'{s.Label}' 등장 {s.Occurrences.Count}회", $"'{s.Label}' · {s.Occurrences.Count} appearance(s)")
        : string.Empty;

    public IReadOnlyList<ObjectOccurrence> ObjectSearchResults
    {
        get => _objectSearchResults;
        private set
        {
            _objectSearchResults = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasObjectSearchResults));
            OnPropertyChanged(nameof(ObjectSearchIndexText));
            SelectedObjectOccurrence = null;
        }
    }

    public bool HasObjectSearchResults => _objectSearchResults.Count > 0;

    public ObjectOccurrence? SelectedObjectOccurrence
    {
        get => _selectedObjectOccurrence;
        set
        {
            if (!Set(ref _selectedObjectOccurrence, value)) return;
            OnPropertyChanged(nameof(ObjectSearchIndexText));
            if (value is not null && HasMedia && !IsBusy) SeekToTimelineMs(value.AnchorMs);
        }
    }

    public string ObjectSearchIndexText
    {
        get
        {
            if (_objectSearchResults.Count == 0) return string.Empty;
            int idx = _selectedObjectOccurrence is null ? -1 : IndexOfRef(_objectSearchResults, _selectedObjectOccurrence);
            return $"{(idx >= 0 ? idx + 1 : 0)}/{_objectSearchResults.Count}";
        }
    }

    /// <summary>Accepts an autocomplete entry: shows its appearances and jumps to the first one.</summary>
    internal void AcceptObjectSuggestion(ObjectSuggestion? suggestion)
    {
        if (suggestion is null) return;
        _objectSearchText = suggestion.Label;
        OnPropertyChanged(nameof(ObjectSearchText));
        ObjectSuggestions = Array.Empty<ObjectSuggestion>();
        SelectedObjectSuggestion = suggestion;
        SelectedObjectOccurrence = _objectSearchResults.FirstOrDefault();
    }

    internal void ClearObjectSearch()
    {
        _objectSearchText = string.Empty;
        OnPropertyChanged(nameof(ObjectSearchText));
        ObjectSuggestions = Array.Empty<ObjectSuggestion>();
        SelectedObjectSuggestion = null;
    }

    internal void StepObjectOccurrence(int delta)
    {
        if (_objectSearchResults.Count == 0) return;
        int idx = _selectedObjectOccurrence is null ? -1 : IndexOfRef(_objectSearchResults, _selectedObjectOccurrence);
        idx = idx < 0 ? (delta > 0 ? 0 : _objectSearchResults.Count - 1)
            : (idx + delta + _objectSearchResults.Count) % _objectSearchResults.Count;
        SelectedObjectOccurrence = _objectSearchResults[idx];
    }

    private static int IndexOfRef<T>(IReadOnlyList<T> list, T item) where T : class
    {
        for (int i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], item)) return i;
        return -1;
    }

    private void SetObjectIndex(IReadOnlyList<ObjectOccurrence>? index, long offset, long timelineDuration)
    {
        var shifted = (index ?? Array.Empty<ObjectOccurrence>())
            .Where(o => o.EndMs >= offset && o.StartMs <= timelineDuration + offset)
            .Select(o =>
            {
                long s = Math.Clamp(o.StartMs - offset, 0, timelineDuration);
                long e = Math.Clamp(o.EndMs - offset, s, timelineDuration);
                return o with { StartMs = s, EndMs = e, AnchorMs = Math.Clamp(o.AnchorMs - offset, s, e) };
            }).ToArray();
        try
        {
            _allObjectSuggestions = ObjectSearchService.BuildSuggestions(shifted);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Object search index failed: {ex.Message}");
            _allObjectSuggestions = Array.Empty<ObjectSuggestion>();
        }
        ClearObjectSearch();
        OnPropertyChanged(nameof(HasObjectIndex));
        OnPropertyChanged(nameof(ObjectSearchPlaceholder));
    }
}
