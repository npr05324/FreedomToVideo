using System.Globalization;
using System.Text;
using FreedomToVideo.AI;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

/// <summary>Kinds of things the timeline scan already sees and the user can search for.</summary>
public enum ObjectKind
{
    Car, Bus, Truck, Motorcycle, Bicycle, Person,
    SignalRed, SignalYellow, SignalGreen, SignalRedArrow,
    Crosswalk, StopLine, SpeedLimitSign, SchoolZone, NoLaneChange, UTurnZone,
    RoadDebris, UnsecuredCargo, OverloadedCargo, Railroad
}

/// <summary>One continuous appearance of an object (a tracked vehicle, a group of pedestrians, a sign...).</summary>
public sealed record ObjectOccurrence(
    ObjectKind Kind,
    VehicleColor Color,
    int? Number,
    long StartMs,
    long EndMs,
    long AnchorMs,
    NormalizedRect? Box,
    int Frames)
{
    public string TimeText => TimeSpan.FromMilliseconds(AnchorMs).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    public string Label => ObjectSearchService.LabelFor(Kind, Color, Number);
    public string ListLabel => $"{TimeText} · {Label}" + (EndMs - StartMs >= 1500
        ? LanguageManager.Pick($" · {(EndMs - StartMs) / 1000.0:0}초", $" · {(EndMs - StartMs) / 1000.0:0}s") : string.Empty);
}

/// <summary>An autocomplete entry: an object (optionally with colour / number) that really appears in this video.</summary>
public sealed class ObjectSuggestion
{
    public ObjectKind Kind { get; init; }
    public VehicleColor Color { get; init; }
    public int? Number { get; init; }
    public IReadOnlyList<ObjectOccurrence> Occurrences { get; init; } = Array.Empty<ObjectOccurrence>();
    internal string[] Aliases { get; init; } = Array.Empty<string>();
    internal bool Specific => Color != VehicleColor.Unknown || Number.HasValue;
    public string Label => ObjectSearchService.LabelFor(Kind, Color, Number);
    public string DisplayText => LanguageManager.Pick(
        $"{Label} · {Occurrences.Count}회 · 처음 {Occurrences[0].TimeText}",
        $"{Label} · {Occurrences.Count}× · first {Occurrences[0].TimeText}");
}

/// <summary>
/// Builds a searchable object index from the scan's per-frame observations (no extra inference) and answers
/// Korean/English autocomplete queries: aliases, partial Hangul while the IME is composing (jamo matching),
/// initial-consonant search (ㅌㄹ → 트럭), colour + kind ("빨간 트럭", "red truck") and sign numbers ("제한속도 50").
/// </summary>
public static class ObjectSearchService
{
    // ------------------------------------------------------------------ vocabulary
    private static readonly Dictionary<ObjectKind, (string Ko, string En, string[] Aliases)> KindWords = new()
    {
        [ObjectKind.Car] = ("승용차", "Car", ["승용차", "자동차", "차", "차량", "승용", "car", "vehicle", "sedan", "suv", "auto"]),
        [ObjectKind.Bus] = ("버스", "Bus", ["버스", "차량", "bus", "vehicle"]),
        [ObjectKind.Truck] = ("트럭", "Truck", ["트럭", "화물차", "화물", "차량", "truck", "lorry", "vehicle"]),
        [ObjectKind.Motorcycle] = ("오토바이", "Motorcycle", ["오토바이", "이륜차", "바이크", "모터사이클", "motorcycle", "motorbike", "bike", "scooter"]),
        [ObjectKind.Bicycle] = ("자전거", "Bicycle", ["자전거", "bicycle", "bike", "cycle"]),
        [ObjectKind.Person] = ("보행자", "Pedestrian", ["보행자", "사람", "행인", "pedestrian", "person", "people", "human", "walker"]),
        [ObjectKind.SignalRed] = ("적색 신호", "Red light", ["적색신호", "빨간불", "빨간신호", "신호등", "신호", "적색", "traffic light", "red light", "signal", "red"]),
        [ObjectKind.SignalYellow] = ("황색 신호", "Yellow light", ["황색신호", "노란불", "노란신호", "신호등", "신호", "황색", "traffic light", "yellow light", "amber", "signal", "yellow"]),
        [ObjectKind.SignalGreen] = ("녹색 신호", "Green light", ["녹색신호", "초록불", "파란불", "신호등", "신호", "녹색", "traffic light", "green light", "signal", "green"]),
        [ObjectKind.SignalRedArrow] = ("적색+좌회전 신호", "Red + left arrow", ["좌회전신호", "좌회전", "화살표", "신호등", "신호", "left arrow", "arrow", "traffic light", "signal"]),
        [ObjectKind.Crosswalk] = ("횡단보도", "Crosswalk", ["횡단보도", "건널목", "crosswalk", "zebra", "pedestrian crossing"]),
        [ObjectKind.StopLine] = ("정지선", "Stop line", ["정지선", "stop line", "stopline"]),
        [ObjectKind.SpeedLimitSign] = ("제한속도 표지", "Speed limit sign", ["제한속도", "속도제한", "속도표지", "표지판", "표지", "speed limit", "speed sign", "sign"]),
        [ObjectKind.SchoolZone] = ("어린이보호구역", "School zone", ["어린이보호구역", "스쿨존", "보호구역", "school zone", "schoolzone"]),
        [ObjectKind.NoLaneChange] = ("진로변경제한선", "No-lane-change line", ["진로변경제한선", "진로변경금지", "실선", "no lane change", "solid line"]),
        [ObjectKind.UTurnZone] = ("유턴구역", "U-turn zone", ["유턴", "유턴구역", "u-turn", "uturn", "u turn"]),
        [ObjectKind.RoadDebris] = ("도로 낙하물", "Road debris", ["낙하물", "장애물", "도로장애물", "떨어진물체", "박스", "라바콘", "debris", "obstacle", "object on road", "cone", "box"]),
        [ObjectKind.UnsecuredCargo] = ("적재불량 화물차", "Unsecured cargo", ["적재불량", "덮개", "화물", "트럭", "unsecured cargo", "cargo", "uncovered", "truck"]),
        [ObjectKind.OverloadedCargo] = ("과적 화물차", "Overloaded cargo", ["과적", "화물", "트럭", "overloaded", "oversized", "cargo", "truck"]),
        [ObjectKind.Railroad] = ("철길건널목", "Railroad crossing", ["철길건널목", "철길", "철도", "건널목", "선로", "railroad", "railway", "rail crossing", "train"])
    };

    private static readonly Dictionary<VehicleColor, (string Ko, string En, string[] Aliases)> ColorWords = new()
    {
        [VehicleColor.White] = ("흰색", "white", ["흰색", "흰", "하얀", "하얀색", "백색", "white"]),
        [VehicleColor.Black] = ("검은색", "black", ["검은색", "검은", "검정", "검정색", "흑색", "black"]),
        [VehicleColor.Gray] = ("회색", "gray", ["회색", "은색", "실버", "쥐색", "gray", "grey", "silver"]),
        [VehicleColor.Red] = ("빨간색", "red", ["빨간색", "빨간", "빨강", "적색", "붉은", "red"]),
        [VehicleColor.Blue] = ("파란색", "blue", ["파란색", "파란", "파랑", "청색", "남색", "blue", "navy"]),
        [VehicleColor.Yellow] = ("노란색", "yellow", ["노란색", "노란", "노랑", "황색", "yellow"]),
        [VehicleColor.Green] = ("초록색", "green", ["초록색", "초록", "녹색", "green"]),
        [VehicleColor.Orange] = ("주황색", "orange", ["주황색", "주황", "오렌지", "orange"])
    };

    public static string LabelFor(ObjectKind kind, VehicleColor color, int? number)
    {
        var (ko, en, _) = KindWords[kind];
        string label = LanguageManager.Pick(ko, en);
        if (color != VehicleColor.Unknown)
        {
            var (cko, cen, _) = ColorWords[color];
            label = LanguageManager.Pick($"{cko} {ko}", $"{cen} {en.ToLowerInvariant()}");
        }
        if (number is int n) label += kind == ObjectKind.SpeedLimitSign ? $" {n} km/h" : $" {n}";
        return label;
    }

    private static bool IsVehicle(ObjectKind k) => k is ObjectKind.Car or ObjectKind.Bus or ObjectKind.Truck or ObjectKind.Motorcycle or ObjectKind.Bicycle;

    // ------------------------------------------------------------------ index building
    internal static ObjectKind? VehicleKindOf(int cocoClassId) => cocoClassId switch
    {
        1 => ObjectKind.Bicycle, 2 => ObjectKind.Car, 3 => ObjectKind.Motorcycle, 5 => ObjectKind.Bus, 7 => ObjectKind.Truck, _ => null
    };

    private static long Ms(double sec) => (long)Math.Round(sec * 1000);

    /// <summary>Collapses per-frame observations into occurrences. Vehicles use the scan's tracker so one car = one entry.</summary>
    internal static List<ObjectOccurrence> BuildIndex(List<AutoViolationScanService.FrameObs> frames, List<AutoViolationScanService.Track> tracks)
    {
        var result = new List<ObjectOccurrence>();

        foreach (var obs in LinkBrokenTracks(tracks.Select(t => t.Obs)))
        {
            if (obs.Count < 2) continue;
            var (best, color) = Signature(obs);
            var anchor = obs.MaxBy(o => o.Box.Width * o.Box.Height);
            result.Add(new ObjectOccurrence(best, color, null, Ms(obs[0].Frame.T), Ms(obs[^1].Frame.T),
                Ms(anchor.Frame.T), anchor.Box, obs.Count));
        }

        AddEpisodes(result, frames, ObjectKind.Person, o => o.Pedestrians.Count > 0 ? o.Pedestrians.MaxBy(p => p.Height) : null, minFrames: 2);
        AddEpisodes(result, frames, ObjectKind.SignalRed, o => o.Signal is { State: TrafficSignalState.Red, ArrowWithRed: false } s ? s.Box : null, 2);
        AddEpisodes(result, frames, ObjectKind.SignalRedArrow, o => o.Signal is { State: TrafficSignalState.Red, ArrowWithRed: true } s ? s.Box : null, 2);
        AddEpisodes(result, frames, ObjectKind.SignalYellow, o => o.Signal is { State: TrafficSignalState.Yellow } s ? s.Box : null, 2);
        AddEpisodes(result, frames, ObjectKind.SignalGreen, o => o.Signal is { State: TrafficSignalState.Green } s ? s.Box : null, 2);
        AddEpisodes(result, frames, ObjectKind.Crosswalk, o => o.Crosswalk is { } c ? new NormalizedRect(c.Left, c.Top, c.Right - c.Left, c.Bottom - c.Top) : null, 2);
        AddEpisodes(result, frames, ObjectKind.StopLine, o => o.StopLine is { } s ? new NormalizedRect(s.X, s.Y, s.Width, s.Height) : null, 2);
        AddEpisodes(result, frames, ObjectKind.SchoolZone, o => o.SchoolZoneMarking ? new NormalizedRect(0.25, 0.55, 0.5, 0.4) : null, 1);
        AddEpisodes(result, frames, ObjectKind.NoLaneChange, o => o.NoLaneChangeLine ? new NormalizedRect(0.2, 0.55, 0.6, 0.4) : null, 1);
        AddEpisodes(result, frames, ObjectKind.UTurnZone, o => o.UTurnZone ? new NormalizedRect(0.2, 0.55, 0.6, 0.4) : null, 1);
        AddEpisodes(result, frames, ObjectKind.RoadDebris, o => o.Debris.Count > 0 ? o.Debris[0] : null, 2);
        AddEpisodes(result, frames, ObjectKind.UnsecuredCargo, o => o.CargoHazards.FirstOrDefault(c => c.Kind == CargoHazardClass.UnsecuredCargo) is { Box.Width: > 0 } c ? c.Box : null, 2);
        AddEpisodes(result, frames, ObjectKind.OverloadedCargo, o => o.CargoHazards.FirstOrDefault(c => c.Kind == CargoHazardClass.OverloadedCargo) is { Box.Width: > 0 } c ? c.Box : null, 2);
        AddEpisodes(result, frames, ObjectKind.Railroad, o => o.Railroad is { } r ? (r.CrossingBox is { } b ? new NormalizedRect(b.X, b.Y, b.Width, b.Height) : new NormalizedRect(0.2, r.RailY - 0.05, 0.6, 0.1)) : null, 2);
        // Speed-limit signs: one episode per read value.
        foreach (int v in frames.Where(o => o.SpeedLimitSign.HasValue).Select(o => o.SpeedLimitSign!.Value).Distinct())
            AddEpisodes(result, frames, ObjectKind.SpeedLimitSign, o => o.SpeedLimitSign == v ? new NormalizedRect(0.6, 0.1, 0.2, 0.25) : null, 1, number: v);

        result.Sort((a, b) => a.AnchorMs.CompareTo(b.AnchorMs));
        return result;
    }

    /// <summary>Majority vehicle kind and colour of one track.</summary>
    private static (ObjectKind Kind, VehicleColor Color) Signature(IReadOnlyList<(AutoViolationScanService.FrameObs Frame, NormalizedRect Box)> obs)
    {
        var kinds = new Dictionary<ObjectKind, int>();
        var colors = new Dictionary<VehicleColor, int>();
        foreach (var (frame, box) in obs)
        {
            int i = frame.Vehicles.IndexOf(box);
            ObjectKind kind = i >= 0 && i < frame.VehicleKinds.Count && VehicleKindOf(frame.VehicleKinds[i]) is { } k ? k : ObjectKind.Car;
            kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
            if (i >= 0 && i < frame.VehicleColors.Count && frame.VehicleColors[i] != VehicleColor.Unknown)
                colors[frame.VehicleColors[i]] = colors.GetValueOrDefault(frame.VehicleColors[i]) + 1;
        }
        ObjectKind best = kinds.Count > 0 ? kinds.MaxBy(p => p.Value).Key : ObjectKind.Car;
        // A colour must win a clear share of the votes; lighting changes otherwise flip it.
        VehicleColor color = colors.Count > 0 && colors.MaxBy(p => p.Value) is var c && c.Value * 2 >= obs.Count
            ? c.Key : VehicleColor.Unknown;
        return (best, color);
    }

    /// <summary>
    /// Re-joins tracks the scan tracker split (occlusion, a missed detection): a later track that starts shortly after an
    /// earlier one ends, near where it ended, with a similar box size, the same kind and a compatible colour is the same vehicle.
    /// </summary>
    internal static List<List<(AutoViolationScanService.FrameObs Frame, NormalizedRect Box)>> LinkBrokenTracks(
        IEnumerable<IReadOnlyList<(AutoViolationScanService.FrameObs Frame, NormalizedRect Box)>> tracks)
    {
        const double maxGapSec = 2.0, maxCenterDist = 0.10;
        var chains = new List<(List<(AutoViolationScanService.FrameObs Frame, NormalizedRect Box)> Obs, ObjectKind Kind, VehicleColor Color)>();
        foreach (var t in tracks.Where(t => t.Count > 0).OrderBy(t => t[0].Frame.T))
        {
            var (kind, color) = Signature(t);
            var head = t[0];
            int bestIdx = -1;
            double bestCost = double.MaxValue;
            for (int c = 0; c < chains.Count; c++)
            {
                var (obs, ck, cc) = chains[c];
                var tail = obs[^1];
                double gap = head.Frame.T - tail.Frame.T;
                if (gap <= 0 || gap > maxGapSec || ck != kind) continue;
                if (cc != VehicleColor.Unknown && color != VehicleColor.Unknown && cc != color) continue;
                if (head.Frame.SceneCut) continue;
                double dx = (head.Box.X + head.Box.Width / 2) - (tail.Box.X + tail.Box.Width / 2);
                double dy = (head.Box.Y + head.Box.Height / 2) - (tail.Box.Y + tail.Box.Height / 2);
                double dist = Math.Sqrt(dx * dx + dy * dy);
                double areaA = tail.Box.Width * tail.Box.Height, areaB = head.Box.Width * head.Box.Height;
                double ratio = areaA > 0 && areaB > 0 ? Math.Max(areaA, areaB) / Math.Min(areaA, areaB) : double.MaxValue;
                if (dist > maxCenterDist || ratio > 2.5) continue;
                double cost = dist + gap * 0.02;
                if (cost < bestCost) { bestCost = cost; bestIdx = c; }
            }
            if (bestIdx >= 0)
            {
                var (obs, ck, cc) = chains[bestIdx];
                obs.AddRange(t);
                chains[bestIdx] = (obs, ck, cc == VehicleColor.Unknown ? color : cc);
            }
            else
                chains.Add((new List<(AutoViolationScanService.FrameObs, NormalizedRect)>(t), kind, color));
        }
        return chains.Select(c => c.Obs).ToList();
    }

    private static void AddEpisodes(List<ObjectOccurrence> into, List<AutoViolationScanService.FrameObs> frames, ObjectKind kind,
        Func<AutoViolationScanService.FrameObs, NormalizedRect?> pick, int minFrames, int? number = null)
    {
        const double gapSec = 1.5;
        var run = new List<(AutoViolationScanService.FrameObs Frame, NormalizedRect Box)>();
        void Flush()
        {
            if (run.Count >= minFrames)
            {
                var anchor = run.MaxBy(r => r.Box.Width * r.Box.Height);
                into.Add(new ObjectOccurrence(kind, VehicleColor.Unknown, number, Ms(run[0].Frame.T), Ms(run[^1].Frame.T),
                    Ms(anchor.Frame.T), anchor.Box, run.Count));
            }
            run.Clear();
        }
        foreach (var o in frames)
        {
            if (o.SceneCut) { Flush(); continue; }
            if (pick(o) is not { } box) continue;
            if (run.Count > 0 && o.T - run[^1].Frame.T > gapSec) Flush();
            run.Add((o, box));
        }
        Flush();
    }

    // ------------------------------------------------------------------ suggestions
    /// <summary>All entries the index supports: each kind, plus each kind+colour / sign number actually seen.</summary>
    public static List<ObjectSuggestion> BuildSuggestions(IReadOnlyList<ObjectOccurrence> index)
    {
        var list = new List<ObjectSuggestion>();
        foreach (var g in index.GroupBy(o => o.Kind))
        {
            var kindAliases = KindWords[g.Key].Aliases;
            list.Add(new ObjectSuggestion
            {
                Kind = g.Key, Color = VehicleColor.Unknown,
                Occurrences = g.OrderBy(o => o.AnchorMs).ToList(),
                Aliases = kindAliases.Append(KindWords[g.Key].Ko).Append(KindWords[g.Key].En.ToLowerInvariant()).ToArray()
            });
            if (IsVehicle(g.Key))
                foreach (var cg in g.Where(o => o.Color != VehicleColor.Unknown).GroupBy(o => o.Color))
                {
                    var colorAliases = ColorWords[cg.Key].Aliases;
                    var combined = colorAliases.SelectMany(c => kindAliases.Select(k => c + k)).Concat(colorAliases.SelectMany(c => kindAliases.Select(k => c + " " + k)));
                    list.Add(new ObjectSuggestion
                    {
                        Kind = g.Key, Color = cg.Key, Occurrences = cg.OrderBy(o => o.AnchorMs).ToList(),
                        Aliases = kindAliases.Concat(colorAliases).Concat(combined).ToArray()
                    });
                }
            if (g.Key == ObjectKind.SpeedLimitSign)
                foreach (var ng in g.Where(o => o.Number.HasValue).GroupBy(o => o.Number!.Value))
                    list.Add(new ObjectSuggestion
                    {
                        Kind = g.Key, Number = ng.Key, Occurrences = ng.OrderBy(o => o.AnchorMs).ToList(),
                        Aliases = kindAliases.Append(ng.Key.ToString(CultureInfo.InvariantCulture))
                            .Concat(kindAliases.Select(k => k + ng.Key.ToString(CultureInfo.InvariantCulture))).ToArray()
                    });
        }
        return list;
    }

    /// <summary>Autocomplete: up to <paramref name="max"/> entries whose aliases cover every typed word.</summary>
    public static List<ObjectSuggestion> Suggest(IReadOnlyList<ObjectSuggestion> all, string query, int max = 8)
    {
        string[] tokens = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return new List<ObjectSuggestion>();
        var scored = new List<(ObjectSuggestion S, int Score)>();
        foreach (ObjectSuggestion s in all)
        {
            int score = 0;
            bool ok = true;
            foreach (string t in tokens)
            {
                int best = 0;
                foreach (string a in s.Aliases) best = Math.Max(best, MatchScore(t, a));
                if (best == 0) { ok = false; break; }
                score += best;
            }
            if (!ok) continue;
            // Specific entries (colour / number) only when the query mentions more than the kind, or as follow-ups.
            // Bare initial consonants (ㅊ, ㅌㄹ) are too ambiguous to count as a colour word.
            bool queryIsSpecific = tokens.Length > 1 || tokens.Any(t => t.Any(char.IsDigit) ||
                (!t.All(ch => ch is >= 'ㄱ' and <= 'ㅎ') && ColorWords.Values.Any(c => c.Aliases.Any(a => MatchScore(t, a) >= 2))));
            if (s.Specific && queryIsSpecific) score += 3;
            if (s.Specific && !queryIsSpecific) score -= 2;
            scored.Add((s, score));
        }
        return scored.OrderByDescending(x => x.Score).ThenByDescending(x => x.S.Occurrences.Count)
            .Select(x => x.S).Take(max).ToList();
    }

    /// <summary>3 = alias starts with the word, 2 = contains it, 1 = initial-consonant match, 0 = no match.</summary>
    internal static int MatchScore(string token, string alias)
    {
        string a = Normalize(alias);
        if (a.StartsWith(token, StringComparison.Ordinal)) return 3;
        string tj = Jamo(token), aj = Jamo(a);
        if (aj.StartsWith(tj, StringComparison.Ordinal)) return 3;     // IME composing: "트러" / "틀" → 트럭
        if (a.Contains(token, StringComparison.Ordinal) || aj.Contains(tj, StringComparison.Ordinal)) return 2;
        if (token.All(IsChoseong) && Choseong(a).Contains(token, StringComparison.Ordinal)) return 1;
        return 0;
    }

    internal static string Normalize(string s) => string.Join(' ', (s ?? string.Empty).Trim().ToLowerInvariant()
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private const string Initials = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
    private const string Medials = "ㅏㅐㅑㅒㅓㅔㅕㅖㅗㅘㅙㅚㅛㅜㅝㅞㅟㅠㅡㅢㅣ";
    private static readonly string[] Finals = ["", "ㄱ", "ㄲ", "ㄱㅅ", "ㄴ", "ㄴㅈ", "ㄴㅎ", "ㄷ", "ㄹ", "ㄹㄱ", "ㄹㅁ", "ㄹㅂ", "ㄹㅅ", "ㄹㅌ", "ㄹㅍ", "ㄹㅎ", "ㅁ", "ㅂ", "ㅂㅅ", "ㅅ", "ㅆ", "ㅇ", "ㅈ", "ㅊ", "ㅋ", "ㅌ", "ㅍ", "ㅎ"];

    private static bool IsChoseong(char c) => Initials.Contains(c);

    /// <summary>Hangul syllables to compatibility jamo (finals split), other characters unchanged.</summary>
    internal static string Jamo(string s)
    {
        var sb = new StringBuilder(s.Length * 3);
        foreach (char c in s)
        {
            if (c is >= '가' and <= '힣')
            {
                int i = c - 0xAC00;
                sb.Append(Initials[i / 588]).Append(Medials[i % 588 / 28]).Append(Finals[i % 28]);
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    internal static string Choseong(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (c is >= '가' and <= '힣') sb.Append(Initials[(c - 0xAC00) / 588]);
            else if (IsChoseong(c)) sb.Append(c);
        return sb.ToString();
    }
}
