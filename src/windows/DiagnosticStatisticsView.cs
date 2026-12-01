using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShapePath = System.Windows.Shapes.Path;

namespace CodexAccountDesk;

internal sealed record DiagnosticModelBadge(string Name, bool HuggingFace)
{
    internal static bool IsHuggingFace(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host is "huggingface.co" or "hf.co" || uri.Host.EndsWith(".huggingface.co", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".endpoints.huggingface.cloud", StringComparison.OrdinalIgnoreCase));
}

internal sealed class DiagnosticStripeGauge : FrameworkElement
{
    private static readonly string[] PhaseKeys = { "diagnostics.stats.other", "diagnostics.stats.model_request", "diagnostics.stats.tools", "diagnostics.stats.approval", "diagnostics.stats.first_text_wait" };
    private static readonly string[] Palette = { "muted", "accent", "success", "warning" };
    internal static readonly DiagnosticPhase[] PhaseOrder = { DiagnosticPhase.Model, DiagnosticPhase.Tool, DiagnosticPhase.Approval, DiagnosticPhase.Other };
    internal static string Label(DiagnosticPhase phase) => Loc.T(PhaseKeys[(int)phase]);
    internal static Brush Color(Burn0Theme theme, DiagnosticPhase phase) => theme.Color(Palette[(int)phase]);
    internal static Brush FirstTextColor(Burn0Theme theme) => theme.Dark ? Brushes.MediumPurple : Brushes.DarkViolet;

    private readonly Brush[] _phases;
    private readonly Brush _track, _firstText;
    private readonly Pen _stripes, _cursor, _cursorOutline;
    private readonly TextBlock _hoverText;
    private readonly Popup _hover;
    private IReadOnlyList<DiagnosticInterval> _intervals = Array.Empty<DiagnosticInterval>();
    private IReadOnlyList<DiagnosticTool> _tools = Array.Empty<DiagnosticTool>();
    private bool _isTimeline;
    private double _elapsed;
    private double? _firstTextMs, _pointerX;
    internal bool HoverOpen => _hover.IsOpen;

    internal DiagnosticStripeGauge(Burn0Theme theme)
    {
        Height = 20;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        FlowDirection = FlowDirection.LeftToRight;
        _track = theme.Color("divider");
        _firstText = FirstTextColor(theme);
        _phases = Palette.Select(theme.Color).Cast<Brush>().Append(_firstText).ToArray();
        var stripe = theme.Color("canvas").Clone(); stripe.Opacity = .22;
        _stripes = new Pen(stripe, 1);
        _cursorOutline = new Pen(Brushes.Black, 3);
        _cursor = new Pen(Brushes.White, 1);
        _hoverText = new TextBlock { FontFamily = theme.Font, FontSize = 12, Foreground = theme.Color("text"), TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
        _hover = new Popup
        {
            PlacementTarget = this, Placement = PlacementMode.RelativePoint, AllowsTransparency = true, IsHitTestVisible = false,
            Child = new Border { Child = _hoverText, Padding = new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(theme.Number("radius")),
                Background = theme.Color("elevated"), BorderBrush = theme.Color("divider"), BorderThickness = new Thickness(1), IsHitTestVisible = false }
        };
        Unloaded += (_, _) => PointAt(null);
    }

    internal void Set(DiagnosticShares shares)
    {
        var durations = new[] { shares.Model, shares.Tools, shares.Approval, shares.Other };
        var offset = 0d;
        var intervals = new List<DiagnosticInterval>();
        for (var i = 0; i < durations.Length; i++)
        {
            if (durations[i] > 0) intervals.Add(new(offset, offset + durations[i], PhaseOrder[i]));
            offset += durations[i];
        }
        Set(shares, offset, intervals, Array.Empty<DiagnosticTool>(), null, false);
    }

    internal void Set(DiagnosticTurn turn) => Set(turn.Shares, turn.ElapsedMs, OverlayFirstText(turn.Timeline, turn.FirstTextWindows), turn.Tools, turn.FirstTextMs, true);

    internal static IReadOnlyList<DiagnosticInterval> OverlayFirstText(IReadOnlyList<DiagnosticInterval> timeline, IReadOnlyList<DiagnosticInterval> windows)
    {
        if (windows.Count == 0) return timeline;
        var painted = new List<DiagnosticInterval>();
        void Add(double start, double end, DiagnosticPhase phase)
        {
            if (end <= start) return;
            if (painted.Count > 0 && painted[^1].Phase == phase && painted[^1].EndMs == start)
                painted[^1] = painted[^1] with { EndMs = end };
            else painted.Add(new(start, end, phase));
        }
        foreach (var phase in timeline)
        {
            var start = phase.StartMs;
            if (phase.Phase is DiagnosticPhase.Model or DiagnosticPhase.Other)
            {
                foreach (var wait in windows)
                {
                    if (wait.EndMs <= start) continue;
                    if (wait.StartMs >= phase.EndMs) break;
                    var waitStart = Math.Max(start, wait.StartMs);
                    Add(start, waitStart, phase.Phase);
                    start = Math.Min(phase.EndMs, wait.EndMs);
                    Add(waitStart, start, DiagnosticPhase.FirstText);
                }
            }
            Add(start, phase.EndMs, phase.Phase);
        }
        return painted;
    }

    private void Set(DiagnosticShares shares, double elapsed, IReadOnlyList<DiagnosticInterval> intervals, IReadOnlyList<DiagnosticTool> tools, double? firstText, bool isTimeline)
    {
        _intervals = intervals;
        _tools = tools;
        _isTimeline = isTimeline;
        _elapsed = elapsed;
        _firstTextMs = firstText;
        var summary = string.Join("\n", DiagnosticStatisticsView.ShareLabels(shares));
        if (firstText is double duration) summary += "\n" + Loc.T("diagnostics.stats.first_text_wait") + " · " + Timing(duration);
        AutomationProperties.SetName(this, summary);
        PointAt(_pointerX);
    }

    private static string Timing(double milliseconds) => milliseconds < 1000
        ? milliseconds.ToString("0.#", Loc.Culture) + " ms"
        : (milliseconds / 1000).ToString("0.##", Loc.Culture) + " s";

    internal string? DetailAt(double x)
    {
        if (_elapsed <= 0 || ActualWidth <= 0 || _intervals.Count == 0 || x < 0 || x > ActualWidth) return null;
        var offset = _elapsed * x / ActualWidth;
        var phase = _intervals.FirstOrDefault(p => offset < p.EndMs) ?? _intervals[^1];
        var duration = phase.EndMs - phase.StartMs;
        if (!_isTimeline) return Loc.F("diagnostics.stats.share", Label(phase.Phase), Timing(duration), duration * 100 / _elapsed);
        var detail = Label(phase.Phase) + " · " + Timing(duration) + "\n" +
            Loc.F("diagnostics.stats.hover_time", Timing(offset), Timing(phase.StartMs), Timing(phase.EndMs));
        if (_firstTextMs is double ttft && offset <= ttft)
            detail += "\n" + Loc.T("diagnostics.stats.first_text_wait") + " · " + Timing(ttft);
        if (phase.Phase is DiagnosticPhase.Tool or DiagnosticPhase.Approval)
        {
            var active = _tools.Where(t => t.StartMs <= offset && offset < t.EndMs).ToArray();
            foreach (var tool in active.Take(3))
                detail += "\n" + tool.Name + " · " + Timing(tool.EndMs - tool.StartMs) + (tool.Completed ? "" : " · " + Loc.T("diagnostics.stats.partial"));
            if (active.Length > 3) detail += "\n" + Loc.F("diagnostics.stats.more_tools", active.Length - 3);
        }
        return detail;
    }

    internal void PointAt(double? x)
    {
        var detail = x.HasValue ? DetailAt(x.Value) : null;
        _pointerX = detail == null ? null : x;
        if (detail == null)
            _hover.IsOpen = false;
        else
        {
            _hoverText.Text = detail;
            _hover.HorizontalOffset = x!.Value + 6;
            _hover.VerticalOffset = ActualHeight + 6;
            _hover.IsOpen = IsLoaded;
        }
        InvalidateVisual();
    }

    protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); PointAt(e.GetPosition(this).X); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); PointAt(e.GetPosition(this).X); }
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); PointAt(null); }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        drawing.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight), 3, 3));
        drawing.DrawRectangle(_track, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_elapsed > 0)
        {
            var scale = ActualWidth / _elapsed;
            foreach (var phase in _intervals)
                drawing.DrawRectangle(_phases[(int)phase.Phase], null, new Rect(scale * phase.StartMs, 0, scale * (phase.EndMs - phase.StartMs), ActualHeight));
            for (double x = -ActualHeight; x < ActualWidth; x += 8)
                drawing.DrawLine(_stripes, new Point(x, ActualHeight), new Point(x + ActualHeight, 0));
        }
        if (_pointerX is double pointer)
        {
            var line = Math.Clamp(Math.Floor(pointer) + .5, .5, Math.Max(.5, ActualWidth - .5));
            drawing.DrawLine(_cursorOutline, new Point(line, 0), new Point(line, ActualHeight));
            drawing.DrawLine(_cursor, new Point(line, 0), new Point(line, ActualHeight));
        }
        drawing.Pop();
    }
}

internal sealed class DiagnosticStatisticsView : Grid
{
    private sealed record ChatRow(ListBoxItem Item, DockPanel Caption, TextBlock Title, TextBlock Info, DiagnosticStripeGauge Gauge,
        FrameworkElement Spinner, FrameworkElement AgentMarker);
    private sealed class SidebarNode(string id, DiagnosticChat? chat)
    {
        internal readonly string Id = id;
        internal readonly DiagnosticChat? Chat = chat;
        internal readonly List<SidebarNode> Children = new();
        internal SidebarNode? Parent;
    }
    private sealed record TurnRow(Border Item, TextBlock Heading, TextBlock Elapsed, TextBlock Metrics, DiagnosticStripeGauge Gauge,
        FrameworkElement Spinner, DockPanel MetadataDisplay, TextBlock Tokens, TextBlock TokenBreakdown)
    {
        internal (string? Model, string? Tier, string? Effort, string? WireEffort, string? ReturnedModel, string? ReturnedTier)? Metadata;
    }
    private readonly Burn0Theme _theme;
    private readonly double _elapsedWidth, _timingWidth;
    private readonly IReadOnlyDictionary<string, DiagnosticModelBadge>? _models;
    private readonly ListBox _sessions;
    private readonly StackPanel _turns = new();
    private readonly TextBlock _heading, _affiliation, _summary, _empty;
    private readonly Button _openChat;
    private readonly Dictionary<string, ChatRow> _chatRows = new();
    private readonly Dictionary<string, ListBoxItem> _groupRows = new();
    private readonly Dictionary<string, TurnRow> _turnRows = new();
    private IReadOnlyList<DiagnosticChat> _snapshot = Array.Empty<DiagnosticChat>();
    private IReadOnlyDictionary<string, NativeHistoryThreads.SidebarEntry>? _sidebar;
    private DiagnosticChat[] _liveChats = Array.Empty<DiagnosticChat>();
    private long _snapshotTick;
    private Func<string, string> _titles = id => id;
    private Func<string, bool> _matched = _ => false;
    private bool _updating;
    internal string? SelectedChat { get; private set; }
    internal static IEnumerable<string> ShareLabels(DiagnosticShares shares)
    {
        var values = new[] { shares.Model, shares.Tools, shares.Approval, shares.Other };
        return DiagnosticStripeGauge.PhaseOrder.Select((phase, i) => Loc.F("diagnostics.stats.share",
            DiagnosticStripeGauge.Label(phase), Duration(values[i]), shares.Total > 0 ? values[i] * 100 / shares.Total : 0));
    }
    internal static string Duration(double milliseconds, bool showTenths = false)
    {
        var rounded = Math.Round(milliseconds / 100, MidpointRounding.AwayFromZero) / 10;
        if (rounded < 60) return rounded.ToString("0.0", Loc.Culture) + "s";
        var seconds = Math.Floor(rounded);
        var duration = TimeSpan.FromSeconds(seconds);
        var hours = (long)duration.TotalHours;
        var secondsLabel = showTenths ? (rounded % 60).ToString("0.0", Loc.Culture) : duration.Seconds.ToString(Loc.Culture);
        return (hours > 0 ? hours.ToString(Loc.Culture) + "h " : "") +
            duration.Minutes.ToString(Loc.Culture) + "m " + secondsLabel + "s";
    }

    internal DiagnosticStatisticsView(Burn0Theme theme, Action<string>? openChat = null, IReadOnlyDictionary<string, DiagnosticModelBadge>? models = null)
    {
        _theme = theme; _models = models; MinHeight = 180;
        _elapsedWidth = NumericLabelWidth(Duration(TimeSpan.FromHours(1).TotalMilliseconds - 100, true), 12, bold: true);
        _timingWidth = NumericLabelWidth(Loc.F("diagnostics.stats.llm_metrics",
            Duration(TimeSpan.FromMinutes(1).TotalMilliseconds - 100), FormatRate(999.9)), 11);
        ColumnDefinitions.Add(new() { Width = new GridLength(260) }); ColumnDefinitions.Add(new());
        SizeChanged += (_, _) => ColumnDefinitions[0].Width = new GridLength(ActualWidth < 720 ? 190 : 260);
        var side = new DockPanel { Margin = new Thickness(0, 0, 18, 0) };
        var caption = Label(Loc.T("diagnostics.stats.sessions"), 12, true); caption.Margin = new Thickness(0, 0, 0, 8); DockPanel.SetDock(caption, Dock.Top); side.Children.Add(caption);
        _sessions = new ListBox { Name = "DiagnosticSessions", Background = theme.Color("canvas"), Foreground = theme.Color("text"),
            BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch, ItemContainerStyle = theme.ListRowStyle() };
        ScrollViewer.SetHorizontalScrollBarVisibility(_sessions, ScrollBarVisibility.Disabled);
        _sessions.SelectionChanged += (_, _) => { if (!_updating && _sessions.SelectedItem is ListBoxItem item && item.Tag is string id) { SelectedChat = id; RenderTurns(); } };
        side.Children.Add(_sessions); Children.Add(side);
        var main = new DockPanel(); Grid.SetColumn(main, 1); Children.Add(main);
        var header = new StackPanel(); DockPanel.SetDock(header, Dock.Top); main.Children.Add(header);
        var titleRow = new DockPanel();
        _openChat = new Button { Name = "DiagnosticOpenChat", Content = Loc.T("diagnostics.stats.open_chat"), FontSize = 12,
            Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        _openChat.Click += (_, _) => { if (SelectedChat != null && _matched(SelectedChat)) openChat?.Invoke(SelectedChat); }; DockPanel.SetDock(_openChat, Dock.Right); titleRow.Children.Add(_openChat);
        _heading = Label(Loc.T("diagnostics.stats.turns"), 15, true); _heading.TextTrimming = TextTrimming.CharacterEllipsis; titleRow.Children.Add(_heading); header.Children.Add(titleRow);
        _affiliation = Label("", 11);
        _affiliation.Name = "DiagnosticChatAffiliation";
        _affiliation.Foreground = theme.Color("muted");
        _affiliation.TextTrimming = TextTrimming.CharacterEllipsis;
        _affiliation.Visibility = Visibility.Collapsed;
        header.Children.Add(_affiliation);
        _summary = Label("", 12); _summary.Foreground = theme.Color("muted"); _summary.Margin = new Thickness(0, 5, 0, 10); header.Children.Add(_summary);
        var legend = new WrapPanel { Margin = new Thickness(0, 0, 0, 12), ToolTip = Loc.T("diagnostics.stats.legend_hint") };
        void AddLegend(string label, Brush brush)
        {
            var entry = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 3) };
            entry.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(2), Background = brush, Margin = new Thickness(0, 0, 5, 0) });
            entry.Children.Add(Label(label, 11)); legend.Children.Add(entry);
        }
        AddLegend(Loc.T("diagnostics.stats.first_text_wait"), DiagnosticStripeGauge.FirstTextColor(theme));
        foreach (var phase in DiagnosticStripeGauge.PhaseOrder) AddLegend(DiagnosticStripeGauge.Label(phase), DiagnosticStripeGauge.Color(theme, phase));
        header.Children.Add(legend);
        _empty = Label(Loc.T("diagnostics.stats.empty"), 13); _empty.TextWrapping = TextWrapping.Wrap; _empty.Margin = new Thickness(0, 20, 0, 0);
        Grid.SetIsSharedSizeScope(_turns, true);
        _turns.Children.Add(_empty);
        main.Children.Add(new ScrollViewer { Name = "DiagnosticTurns", Content = _turns, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
    }

    private TextBlock Label(string text, double size, bool bold = false) => new() { Text = text, FontFamily = _theme.Font, FontSize = size, Foreground = _theme.Color("text"), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
    private double NumericLabelWidth(string sample, double size, bool bold = false)
    {
        var label = Label(sample, size, bold);
        Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Ceiling(label.DesiredSize.Width);
    }
    private FrameworkElement Spinner(string name, Thickness margin)
    {
        var spinner = Burn0Theme.LoadingSpinner();
        spinner.Name = name; spinner.Margin = margin; spinner.Stroke = _theme.Color("accent");
        spinner.VerticalAlignment = VerticalAlignment.Center;
        return spinner;
    }

    private static (string Name, int Bolts, bool Filled) Speed(string? tier) => tier switch
    {
        "default" or "standard" => ("Standard", 1, false),
        "priority" or "fast" => ("Fast", 1, true),
        "ultrafast" => ("UltraFast", 2, true),
        _ => (tier ?? Loc.T("diagnostics.stats.badge_unknown"), 0, false)
    };

    private static readonly Lazy<Task<BitmapSource?>> HuggingFaceIcon = new(LoadHuggingFaceIcon);

    private static async Task<BitmapSource?> LoadHuggingFaceIcon()
    {
        const string logo = "https://huggingface.co/datasets/huggingface/brand-assets/resolve/7e7df7da9642aaae2ad311be8bf12a63dddbc6d2/hf-logo.png";
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 256 * 1024 };
        try
        {
            var bytes = await client.GetByteArrayAsync(logo).ConfigureAwait(false);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != "9CF16F4F32604EAF76DABBDF47701EEA5A768EBCC7296ACC1D1758181F71DB73")
                return null;
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.DecodePixelWidth = 36; bitmap.StreamSource = stream; bitmap.EndInit();
            bitmap.Freeze(); return bitmap;
        }
        catch (HttpRequestException) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    private static async void ApplyHuggingFaceIcon(Image icon)
    {
        if (await HuggingFaceIcon.Value is not { } logo) return;
        icon.Source = logo;
        icon.Visibility = Visibility.Visible;
    }

    private static readonly Geometry Lightning = Geometry.Parse("M7.5 1L1 8.5H5L3.5 14L10 6.5H6Z");

    private FrameworkElement SpeedIcon(int bolts, bool filled)
    {
        if (bolts == 0)
            return Label("—", 11);

        var brush = _theme.Color(filled ? "accent" : "muted");
        var icon = new Canvas { Width = bolts == 2 ? 15 : 11, Height = 15, Background = Brushes.Transparent };
        icon.Children.Add(new ShapePath { Data = Lightning, Fill = filled ? brush : null, Stroke = brush, StrokeLineJoin = PenLineJoin.Round });
        if (bolts == 2)
        {
            var front = new ShapePath { Data = Lightning, Fill = brush, Stroke = _theme.Color("canvas"), StrokeThickness = 1.25, StrokeLineJoin = PenLineJoin.Round };
            Canvas.SetLeft(front, 4);
            icon.Children.Add(front);
        }
        return icon;
    }

    private void RenderMetadata(TurnRow row, DiagnosticTurn turn)
    {
        var metadata = (turn.Model, turn.Tier, turn.Effort, turn.WireEffort, turn.ReturnedModel, turn.ReturnedTier);
        if (row.Metadata == metadata) return;
        row.Metadata = metadata;
        var display = row.MetadataDisplay;
        display.Children.Clear();
        var unknown = Loc.T("diagnostics.stats.badge_unknown");
        var model = turn.Model != null ? _models?.GetValueOrDefault(turn.Model) : null;
        if (model?.HuggingFace == true)
        {
            var brand = new Image { Width = 14, Height = 14, Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            DockPanel.SetDock(brand, Dock.Left);
            display.Children.Add(brand);
            ApplyHuggingFaceIcon(brand);
        }
        var speed = Speed(turn.Tier);
        var icon = SpeedIcon(speed.Bolts, speed.Filled);
        icon.Name = "DiagnosticTurnSpeed";
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.Margin = new Thickness(0, 0, 5, 0);
        var speedDetail = Loc.F("diagnostics.stats.badge_speed", speed.Name, turn.Tier ?? unknown, turn.ReturnedTier ?? unknown);
        icon.ToolTip = Hover(speedDetail);
        AutomationProperties.SetName(icon, speedDetail);
        DockPanel.SetDock(icon, Dock.Left);
        display.Children.Add(icon);

        var ultra = string.Equals(turn.Effort, "ultra", StringComparison.OrdinalIgnoreCase);
        var effort = Label(ultra ? "Ultra" : turn.Effort ?? "—", 11, bold: ultra);
        effort.Name = "DiagnosticTurnEffort";
        effort.Foreground = ultra ? (_theme.Dark ? Brushes.Plum : Brushes.DarkViolet) : _theme.Color("muted");
        effort.Margin = new Thickness(8, 0, 0, 0);
        effort.VerticalAlignment = VerticalAlignment.Center;
        var effortDetail = Loc.F("diagnostics.stats.badge_effort", turn.Effort ?? unknown);
        if (turn.WireEffort is { } wireEffort && !string.Equals(turn.Effort, wireEffort, StringComparison.OrdinalIgnoreCase))
            effortDetail += "\n" + Loc.F("diagnostics.stats.wire_effort", wireEffort);
        effort.ToolTip = Hover(effortDetail);
        DockPanel.SetDock(effort, Dock.Right);
        display.Children.Add(effort);

        var requested = model?.Name ?? turn.Model;
        var modelName = Label(requested ?? turn.ReturnedModel ?? "—", 12);
        modelName.Name = "DiagnosticTurnModel";
        modelName.VerticalAlignment = VerticalAlignment.Center;
        modelName.TextTrimming = TextTrimming.CharacterEllipsis;
        modelName.ToolTip = Hover(Loc.F("diagnostics.stats.badge_model", requested ?? unknown, turn.ReturnedModel ?? unknown));
        display.Children.Add(modelName);
    }

    private NativeHistoryThreads.SidebarEntry? Entry(string id) => _sidebar?.GetValueOrDefault(id);
    private bool Pinned(string id) => Entry(id) is { PinnedRank: < int.MaxValue };

    private string ChatDisplayTitle(string id)
    {
        var entry = Entry(id);
        var name = string.IsNullOrWhiteSpace(entry?.Title) ? entry?.Agent?.Name : entry.Title;
        return (name ?? (entry?.Agent == null ? _titles(id) : Loc.T("diagnostics.stats.subagent"))).ReplaceLineEndings(" ");
    }

    private string ParentTitle(string id) => Entry(id) is { } entry &&
        (!string.IsNullOrWhiteSpace(entry.Title) || !string.IsNullOrWhiteSpace(entry.Agent?.Name))
        ? ChatDisplayTitle(id) : Loc.T("diagnostics.stats.parent_unavailable");

    private string? AgentAffiliation(string id) => Entry(id)?.Agent is { } agent
        ? Loc.F("diagnostics.stats.subagent_parent", agent.ParentThreadId is string parent ? ParentTitle(parent) : Loc.T("diagnostics.stats.parent_unavailable"))
        : null;

    private SidebarNode[] SidebarRoots(IReadOnlyList<DiagnosticChat> chats)
    {
        var nodes = chats.ToDictionary(chat => chat.Id, chat => new SidebarNode(chat.Id, chat));
        foreach (var chat in chats)
        {
            var seen = new HashSet<string> { chat.Id };
            var parents = new List<string>();
            var id = chat.Id;
            while (!Pinned(id) && Entry(id)?.Agent?.ParentThreadId is string parent && seen.Add(parent))
            {
                parents.Add(parent);
                id = parent;
            }
            if (!Pinned(id) && Entry(id)?.Agent?.ParentThreadId is string repeated && seen.Contains(repeated)) continue;
            var child = nodes[chat.Id];
            foreach (var parent in parents)
            {
                if (!nodes.TryGetValue(parent, out var node)) nodes[parent] = node = new(parent, null);
                if (child.Parent == null) { child.Parent = node; node.Children.Add(child); }
                child = node;
            }
        }
        return nodes.Values.Where(node => node.Parent == null).ToArray();
    }

    private ListBoxItem SidebarHeader(string key, string name, int depth = 0, string? detail = null)
    {
        if (!_groupRows.TryGetValue(key, out var header))
        {
            var label = Label("", 11, true);
            label.Foreground = _theme.Color("muted");
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            header = new ListBoxItem { Content = label, IsEnabled = false, Focusable = false, Padding = new Thickness(0) };
            _groupRows[key] = header;
        }
        var caption = (TextBlock)header.Content;
        caption.Margin = new Thickness(7 + Math.Min(depth, 3) * 10, 6, 0, 2);
        caption.Text = name;
        header.ToolTip = detail == null ? null : Hover(detail);
        ToolTipService.SetShowOnDisabled(header, detail != null);
        return header;
    }

    private ChatRow GetChatRow(string id)
    {
        if (_chatRows.TryGetValue(id, out var row)) return row;
        var content = new Grid { Height = 32, Margin = new Thickness(7, 0, 7, 0) };
        content.ColumnDefinitions.Add(new());
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new() { Width = new GridLength(44) });
        var title = Label("", 12, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        var info = Label("", 11);
        info.Foreground = _theme.Color("muted");
        info.Margin = new Thickness(8, 0, 8, 0);
        info.VerticalAlignment = VerticalAlignment.Center;
        var gauge = new DiagnosticStripeGauge(_theme) { Height = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(info, 1);
        Grid.SetColumn(gauge, 2);
        var caption = new DockPanel();
        var agent = new ShapePath
        {
            Name = "DiagnosticSubagentMarker", Data = Geometry.Parse("M2,1 V8 H8"), Stroke = _theme.Color("muted"),
            StrokeThickness = 1.25, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Width = 10, Height = 10, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var spinner = Spinner("DiagnosticChatSpinner", new Thickness(0, 0, 5, 0));
        DockPanel.SetDock(agent, Dock.Left);
        DockPanel.SetDock(spinner, Dock.Left);
        caption.Children.Add(agent);
        caption.Children.Add(spinner);
        caption.Children.Add(title);
        content.Children.Add(caption);
        content.Children.Add(info);
        content.Children.Add(gauge);
        var item = new ListBoxItem { Content = content, Tag = id, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0), BorderThickness = new Thickness(0) };
        return _chatRows[id] = new(item, caption, title, info, gauge, spinner, agent);
    }

    internal void Render(IReadOnlyList<DiagnosticChat> chats, Func<string, string> titles, Func<string, bool>? matched = null,
        IReadOnlyDictionary<string, NativeHistoryThreads.SidebarEntry>? sidebar = null, long? snapshotTick = null)
    {
        _snapshot = chats; _sidebar = sidebar; _titles = titles; _matched = matched ?? (_ => false); _updating = true;
        _snapshotTick = snapshotTick ?? Stopwatch.GetTimestamp();
        _liveChats = chats.Where(chat => chat.Turns.Any(turn => turn.Running)).ToArray();
        (int Rank, string Key, string Title) Group(SidebarNode node)
        {
            if (Pinned(node.Id)) return (0, "pinned", Loc.T("diagnostics.stats.pinned"));
            var entry = Entry(node.Id);
            if (entry?.Project is string project) return (1, "project:" + project, entry.ProjectName ?? Loc.T("diagnostics.stats.sessions"));
            if (node.Chat == null || entry?.Agent != null) return (3, "agents", Loc.T("diagnostics.stats.subagents"));
            return (2, "ungrouped", Loc.T("diagnostics.stats.sessions"));
        }
        var groups = SidebarRoots(chats).Select(node => (Node: node, Group: Group(node))).GroupBy(pair => pair.Group.Key)
            .OrderBy(group => group.First().Group.Rank)
            .ThenBy(group => group.Key == "pinned" ? 0 : group.Min(pair => Entry(pair.Node.Id)?.ProjectRank ?? int.MaxValue))
            .ThenBy(group => group.Key, StringComparer.Ordinal);
        var desired = new List<ListBoxItem>();
        var captured = chats.Select(chat => chat.Id).ToHashSet();
        foreach (var absent in _chatRows.Keys.Where(id => !captured.Contains(id)).ToArray()) { _sessions.Items.Remove(_chatRows[absent].Item); _chatRows.Remove(absent); }
        string? firstChat = null;
        foreach (var group in groups)
        {
            if (sidebar != null) desired.Add(SidebarHeader(group.Key, group.First().Group.Title));
            foreach (var (node, _) in group.OrderBy(pair => Pinned(pair.Node.Id) ? Entry(pair.Node.Id)!.PinnedRank : Entry(pair.Node.Id)?.ChatRank ?? int.MaxValue)
                .ThenByDescending(pair => Entry(pair.Node.Id)?.Recency ?? 0))
                Append(node, 0);
        }
        void Append(SidebarNode node, int depth)
        {
            if (node.Chat is { } chat)
            {
                var row = GetChatRow(chat.Id);
                var title = ChatDisplayTitle(chat.Id);
                var affiliation = AgentAffiliation(chat.Id);
                row.Title.Text = title;
                row.Title.FontWeight = affiliation == null ? FontWeights.SemiBold : FontWeights.Normal;
                row.Caption.Margin = new Thickness(Math.Min(depth, 3) * 10, 0, 0, 0);
                row.AgentMarker.Visibility = affiliation == null ? Visibility.Collapsed : Visibility.Visible;
                AutomationProperties.SetName(row.Item, affiliation == null ? title : title + " · " + affiliation);
                row.Title.ToolTip = Hover(title + (affiliation == null ? "" : "\n" + affiliation) + "\n" + chat.Id + "\n" +
                    Loc.F("diagnostics.stats.session_summary", chat.Turns.Count, Duration(chat.Shares.Total)) + (_matched(chat.Id) ? "" : "\n" + Loc.T("diagnostics.stats.unmatched")));
                row.Info.Text = Duration(chat.Shares.Total);
                row.Gauge.Set(chat.Shares);
                row.Spinner.Visibility = chat.Turns.Any(turn => turn.Running) ? Visibility.Visible : Visibility.Collapsed;
                desired.Add(row.Item);
                firstChat ??= chat.Id;
            }
            else
            {
                var title = ParentTitle(node.Id);
                desired.Add(SidebarHeader("parent:" + node.Id, title, depth, title + "\n" + node.Id));
            }
            foreach (var child in node.Children.OrderBy(child => Entry(child.Id)?.ChatRank ?? int.MaxValue)
                .ThenByDescending(child => Entry(child.Id)?.Recency ?? 0)) Append(child, depth + 1);
        }
        var activeRows = desired.ToHashSet();
        foreach (var stale in _groupRows.Where(pair => !activeRows.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
        { _sessions.Items.Remove(_groupRows[stale]); _groupRows.Remove(stale); }
        for (var i = 0; i < desired.Count; i++)
        {
            var current = _sessions.Items.IndexOf(desired[i]);
            if (current == i) continue;
            if (current >= 0) _sessions.Items.RemoveAt(current);
            _sessions.Items.Insert(i, desired[i]);
        }
        if (SelectedChat == null || !captured.Contains(SelectedChat)) SelectedChat = firstChat;
        _sessions.SelectedItem = SelectedChat == null ? null : _chatRows[SelectedChat].Item;
        _updating = false; RenderTurns();
        UpdateLiveElapsed();
    }

    internal void UpdateLiveElapsed() => UpdateLiveElapsed(Stopwatch.GetElapsedTime(_snapshotTick).TotalMilliseconds);

    internal void UpdateLiveElapsed(double sinceSnapshot)
    {
        foreach (var chat in _liveChats)
        {
            var running = false;
            var elapsed = chat.Shares.Total;
            foreach (var turn in chat.Turns)
            {
                if (!turn.Running) continue;
                elapsed += Math.Min(sinceSnapshot, turn.LiveRemainingMs);
                running |= sinceSnapshot < turn.LiveRemainingMs;
            }
            var row = _chatRows[chat.Id];
            row.Info.Text = Duration(elapsed, running);
            row.Spinner.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            if (chat.Id != SelectedChat) continue;
            _summary.Text = Summary(chat, elapsed, running);
            foreach (var turn in chat.Turns)
            {
                if (!turn.Running) continue;
                var active = sinceSnapshot < turn.LiveRemainingMs;
                var turnElapsed = turn.ElapsedMs + Math.Min(sinceSnapshot, turn.LiveRemainingMs);
                var current = _turnRows[turn.Key];
                current.Elapsed.Text = Duration(turnElapsed, active);
                current.Spinner.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                current.Metrics.Text = TurnMetrics(turn, turnElapsed);
            }
        }
    }

    private static string Summary(DiagnosticChat chat, double elapsed, bool showTenths = false) =>
        Loc.T("diagnostics.stats.total") + " " + Duration(elapsed, showTenths) + " · " + Loc.F("diagnostics.stats.calls", chat.Turns.Sum(t => t.Calls), chat.Turns.Sum(t => t.Errors));

    private static string FormatTokens(long? count) => count?.ToString("N0", Loc.Culture) ?? "—";
    private static string FormatRate(double? rate) => rate?.ToString("0.0", Loc.Culture) ?? "—";
    private static string TurnMetrics(DiagnosticTurn turn, double elapsedMs) =>
        Loc.F("diagnostics.stats.llm_metrics", turn.FirstTextMs is double firstText ? Duration(firstText) : "—",
            FormatRate(turn.AverageOutputTps(elapsedMs)));

    private void RenderTurns()
    {
        var chat = _snapshot.FirstOrDefault(c => c.Id == SelectedChat);
        _openChat.IsEnabled = chat != null && _matched(chat.Id);
        _empty.Visibility = chat == null ? Visibility.Visible : Visibility.Collapsed;
        if (chat == null)
        {
            foreach (var row in _turnRows.Values) _turns.Children.Remove(row.Item);
            _turnRows.Clear(); _heading.Text = Loc.T("diagnostics.stats.turns"); _summary.Text = "";
            _affiliation.Visibility = Visibility.Collapsed;
            return;
        }
        _heading.Text = ChatDisplayTitle(chat.Id); _heading.ToolTip = chat.Id;
        var affiliation = AgentAffiliation(chat.Id);
        _affiliation.Text = affiliation ?? "";
        _affiliation.Visibility = affiliation == null ? Visibility.Collapsed : Visibility.Visible;
        _affiliation.ToolTip = affiliation == null ? null : Hover(affiliation);
        _summary.Text = Summary(chat, chat.Shares.Total);
        foreach (var absent in _turnRows.Keys.Where(id => !chat.Turns.Any(t => t.Key == id)).ToArray()) { _turns.Children.Remove(_turnRows[absent].Item); _turnRows.Remove(absent); }
        for (var i = 0; i < chat.Turns.Count; i++)
        {
            var turn = chat.Turns[i];
            if (!_turnRows.TryGetValue(turn.Key, out var row))
            {
                var content = new StackPanel { Margin = new Thickness(0, 7, 4, 7) };
                var top = new Grid { MinHeight = 21, ClipToBounds = true };
                var heading = Label("", 12, true);
                heading.Name = "DiagnosticTurnNumber";
                heading.Margin = new Thickness(0, 0, 8, 0);
                heading.VerticalAlignment = VerticalAlignment.Center;
                var spinner = Spinner("DiagnosticTurnSpinner", new Thickness(0, 0, 5, 0));
                spinner.HorizontalAlignment = HorizontalAlignment.Left;
                top.ColumnDefinitions.Add(new() { Width = new GridLength(spinner.Width + spinner.Margin.Right) });
                top.ColumnDefinitions.Add(new() { Width = GridLength.Auto, SharedSizeGroup = "TurnNumber" });
                top.ColumnDefinitions.Add(new() { Width = new GridLength(_elapsedWidth) });
                top.ColumnDefinitions.Add(new());
                top.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var elapsed = Label("", 12, true);
                elapsed.Name = "DiagnosticTurnElapsed";
                Typography.SetNumeralAlignment(elapsed, FontNumeralAlignment.Tabular);
                var elapsedBox = new Viewbox { Child = elapsed, StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                var tokens = Label("", 12);
                tokens.Name = "DiagnosticTurnTokens";
                tokens.TextAlignment = TextAlignment.Right;
                var breakdown = Label("", 11);
                breakdown.Name = "DiagnosticTurnTokenBreakdown";
                breakdown.TextAlignment = TextAlignment.Right;
                breakdown.Foreground = _theme.Color("muted");
                var tokenColumn = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                tokenColumn.Children.Add(tokens);
                tokenColumn.Children.Add(breakdown);
                var metadata = new DockPanel { Margin = new Thickness(12, 0, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
                Grid.SetColumn(heading, 1);
                Grid.SetColumn(elapsedBox, 2);
                Grid.SetColumn(metadata, 3);
                Grid.SetColumn(tokenColumn, 4);
                top.Children.Add(spinner);
                top.Children.Add(heading);
                top.Children.Add(elapsedBox);
                top.Children.Add(metadata);
                top.Children.Add(tokenColumn);
                content.Children.Add(top);
                var bottom = new Grid { Margin = new Thickness(0, 5, 0, 0) };
                bottom.ColumnDefinitions.Add(new() { Width = new GridLength(_timingWidth + 10) });
                bottom.ColumnDefinitions.Add(new());
                var metrics = Label("", 11);
                metrics.Name = "DiagnosticTurnTiming";
                Typography.SetNumeralAlignment(metrics, FontNumeralAlignment.Tabular);
                var metricsBox = new Viewbox { Child = metrics, StretchDirection = StretchDirection.DownOnly,
                    Margin = new Thickness(0, 0, 10, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
                var gauge = new DiagnosticStripeGauge(_theme) { VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(gauge, 1);
                bottom.Children.Add(metricsBox);
                bottom.Children.Add(gauge);
                content.Children.Add(bottom);
                var item = new Border { Name = "DiagnosticTurnRow", Child = content, BorderBrush = _theme.Color("divider"), BorderThickness = new Thickness(0, 0, 0, 1) };
                ToolTipService.SetShowDuration(heading, 20000);
                ToolTipService.SetShowDuration(elapsed, 20000);
                row = new(item, heading, elapsed, metrics, gauge, spinner, metadata, tokens, breakdown); _turnRows[turn.Key] = row; _turns.Children.Insert(Math.Min(i + 1, _turns.Children.Count), item);
            }
            var status = turn.Running ? Loc.T("diagnostics.stats.running") : turn.Status switch { "failed" => Loc.T("diagnostics.stats.failed"), "captureEnded" or "interrupted" => Loc.T("diagnostics.stats.capture_ended"), _ => Loc.T("diagnostics.stats.completed") };
            row.Heading.Text = Loc.F("diagnostics.stats.turn_label", chat.Turns.Count - i);
            row.Elapsed.Text = Duration(turn.ElapsedMs);
            row.Spinner.Visibility = turn.Running ? Visibility.Visible : Visibility.Collapsed;
            row.Gauge.Set(turn);
            RenderMetadata(row, turn);
            var input = FormatTokens(turn.Input);
            var output = FormatTokens(turn.Output);
            row.Tokens.Text = Loc.F("diagnostics.stats.turn_tokens", FormatTokens(turn.TotalTokens));
            row.TokenBreakdown.Text = Loc.F("diagnostics.stats.token_breakdown", input, output);
            row.Tokens.ToolTip = Hover(Loc.F("diagnostics.stats.tokens", input, output, FormatTokens(turn.Cached)));
            row.Metrics.Text = TurnMetrics(turn, turn.ElapsedMs);
            row.Metrics.ToolTip = Hover(Loc.T("diagnostics.stats.turn_tps_hint") + "\n" + Loc.T("diagnostics.stats.timing_hint") +
                (!turn.Llm.Any(c => c.Precise) ? "\n" + Loc.T("diagnostics.stats.timing_unavailable") : "\n" + Loc.T("diagnostics.stats.recent_calls") + "\n" +
                    string.Join("\n", turn.Llm.TakeLast(3).Select((call, index) => Loc.F("diagnostics.stats.call_timing",
                        turn.Llm.Count - Math.Min(3, turn.Llm.Count) + index + 1, call.TtftMs.HasValue ? Duration(call.TtftMs.Value) : "—",
                        FormatRate(call.StreamTpsApprox), FormatRate(call.EndToEndTps), call.MaxGapMs.HasValue && !call.Ambiguous ? Duration(call.MaxGapMs.Value) : "—",
                        call.P95GapMs.HasValue && !call.Ambiguous ? Duration(call.P95GapMs.Value) : "—", call.Chunks)))));
            var detail = status + (turn.Partial ? " · " + Loc.T("diagnostics.stats.partial") : "") + "\n" +
                turn.Started.ToLocalTime().ToString("G", Loc.Culture) + "\n" + Loc.F("diagnostics.stats.calls", turn.Calls, turn.Errors) + "\n" + string.Join("\n", ShareLabels(turn.Shares)) +
                "\n\n" + (turn.Model ?? "—") + (turn.Tier == null ? "" : " · " + turn.Tier) + "\n" + turn.Id +
                (turn.Partial ? "\n" + Loc.T("diagnostics.stats.partial_hint") : "");
            row.Heading.ToolTip = Hover(detail);
            row.Elapsed.ToolTip = Hover(detail);
        }
    }
    private static TextBlock Hover(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
}
