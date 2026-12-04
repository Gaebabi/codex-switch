using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CodexAccountDesk;
using CodexSwitch.Diagnostics;

internal static class Program
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    private static IEnumerable<DependencyObject> All(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var descendant in All(child)) yield return descendant;
    }
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--inspect-events")
        {
            var measured = new DiagnosticStatistics();
            foreach (var line in File.ReadLines(args[1])) { using var record = JsonDocument.Parse(line); measured.Apply("real-probe", record.RootElement); }
            var result = measured.Snapshot(DateTimeOffset.UtcNow).Select(chat => new { chat.Id, Turns = chat.Turns.Select(turn => new
            {
                turn.Id, turn.ElapsedMs, turn.Calls, turn.Errors, turn.Input, turn.Output, turn.TotalTokens, turn.FirstTextMs, turn.Shares, turn.Tools,
                turn.Model, turn.Effort, turn.WireEffort, turn.Tier, turn.ReturnedModel, turn.ReturnedTier,
                Timeline = turn.Timeline.Select(segment => new { segment.StartMs, segment.EndMs, Phase = segment.Phase.ToString() }),
                Llm = turn.Llm.Select(call => new { call.Precise, call.Ambiguous, call.TtftMs, call.StreamTpsApprox, call.EndToEndTps, call.MaxGapMs, call.P95GapMs, call.Chunks, call.DeliveredTokens })
            }) });
            Console.WriteLine(JsonSerializer.Serialize(result)); return;
        }
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "RelayUi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var checks = StatisticsContracts.Run(); Loc.SetLanguage("en");
            var nativeTitles = TitleContracts.Verify(root); checks += 2;
            var workspaceSidebar = TitleContracts.VerifyWorkspaceSidebar(root); checks++;
            string? launcher = null;
            var native = Path.Combine(root, "codex.exe"); var relay = Path.Combine(root, "relay.exe"); File.WriteAllText(native, "fixture"); File.WriteAllText(relay, "fixture");
            var state = new RelayInstallation(Path.Combine(root, "state"), relay, () => launcher, v => launcher = v);
            var application = new Application(); var owner = new Window();
            new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
            var statistics = StatisticsContracts.Fixture();
            var capturedSnapshot = statistics.Snapshot(DateTimeOffset.UtcNow);
            var openedChats = new List<string>();
            var window = new DiagnosticRelayWindow(owner, native, state, relayExecutable: relay, statistics: statistics, openChat: openedChats.Add);
            if (launcher != null) throw new Exception("Opening diagnostics changed the launch configuration."); checks++;
            Button ButtonNamed(string name) => All(window).OfType<Button>().Single(b => b.Name == name);
            var mode = All(window).OfType<MenuItem>().Single(item => item.Name == "DiagnosticModeSwitch");
            mode.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (!state.Enabled || !mode.IsChecked) throw new Exception("ON did not use the shared switch or activate the relay."); checks++;
            mode.ApplyTemplate();
            if (!mode.IsCheckable || mode.Template.FindName("track", mode) == null)
                throw new Exception("The relay mode is not using the model visibility template."); checks++;
            mode.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (launcher != null || state.RequestedMode != "off_requested" || mode.IsChecked) throw new Exception("OFF did not restore bundled native discovery."); checks++;
            if (!Equals(mode.Header, Loc.T("diagnostics.off"))) throw new Exception("The toggle label did not follow the requested mode."); checks++;
            var liveStats = new DiagnosticStatistics();
            var desktop = new SessionActivityLedger();
            desktop.Discover("desktop-chat", "client");
            using (var snapshot = JsonDocument.Parse("""
                {"type":"snapshot","revision":1,"conversationState":{"threadRuntimeStatus":{"type":"active"},
                 "turns":[{"turnId":"live-turn","status":"inProgress"}]}}
                """)) desktop.Apply("desktop-chat", "client", snapshot.RootElement);
            desktop.CompleteDiscovery();
            {
                var reopened = new DiagnosticRelayWindow(owner, Path.Combine(root, "new-discovery", "codex.exe"), state,
                    relayExecutable: relay, statistics: liveStats, observeDesktop: desktop.ObservedThreads);
                var liveMode = All(reopened).OfType<MenuItem>().Single(item => item.Name == "DiagnosticModeSwitch");
                liveMode.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var observed = liveStats.Snapshot(DateTimeOffset.UtcNow).Single().Turns.Single();
                if (!state.Enabled || !liveMode.IsChecked || !observed.Running || !observed.Partial || observed.FirstTextMs.HasValue ||
                    !All(reopened).OfType<TextBlock>().Any(block => block.Text == Loc.T("diagnostics.stats.desktop_live")))
                    throw new Exception("OFF to ON must keep the saved native identity and start observing the active desktop before any relay starts."); checks++;
                liveMode.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (liveStats.Snapshot(DateTimeOffset.UtcNow).Single().Turns.Single().Running)
                    throw new Exception("Turning OFF must end the desktop observation."); checks++;
                launcher = "foreign-launcher";
                liveMode.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                reopened.RefreshStatistics();
                if (liveMode.IsChecked || launcher != "foreign-launcher" ||
                    !All(reopened).OfType<TextBlock>().Any(block => block.Text.Contains("Another program changed CODEX_CLI_PATH", StringComparison.Ordinal)))
                    throw new Exception("A failed ON must preserve both the foreign override and the visible reason."); checks++;
                launcher = null;
                reopened.Close();
            }
            var incremental = new DiagnosticStatistics(); var feed = new DiagnosticEventFeed(state, incremental);
            var feedEpoch = DateTimeOffset.UtcNow;
            string Packet(int ms, string method) => JsonSerializer.Serialize(new { at = feedEpoch.AddMilliseconds(ms), monotonicTicks = (long)ms * 10000, frequency = 10000000, data = new { kind = "native_protocol", thread = "feed-chat", turn = "feed-turn", method, status = "completed" } });
            var firstPacket = System.Text.Encoding.UTF8.GetBytes(Packet(0, "turn/started") + "\n");
            File.WriteAllBytes(state.Events, firstPacket[..(firstPacket.Length / 2)]); feed.Read(CancellationToken.None).GetAwaiter().GetResult();
            if (incremental.Snapshot(DateTimeOffset.UtcNow).Count != 0) throw new Exception("An incomplete log line was treated as a complete event."); checks++;
            using (var append = new FileStream(state.Events, FileMode.Append)) append.Write(firstPacket[(firstPacket.Length / 2)..]);
            feed.Read(CancellationToken.None).GetAwaiter().GetResult(); feed.Read(CancellationToken.None).GetAwaiter().GetResult();
            File.Move(state.Events, state.Events + ".previous"); File.WriteAllText(state.Events, Packet(10, "turn/completed") + "\n"); feed.Read(CancellationToken.None).GetAwaiter().GetResult();
            var captured = incremental.Snapshot(DateTimeOffset.UtcNow).Single().Turns;
            if (captured.Count != 1 || captured[0].Running || Math.Abs(captured[0].ElapsedMs - 10) > .1) throw new Exception("Incremental/rotated logs duplicated or lost a turn."); checks++;
            var recent = Path.Combine(Path.GetDirectoryName(state.Events)!, "events-new.jsonl");
            var history = Path.Combine(Path.GetDirectoryName(state.Events)!, "events-old.jsonl");
            using (var gap = File.Create(history)) gap.SetLength(5 * 1024 * 1024);
            File.SetLastWriteTimeUtc(history, DateTime.UtcNow.AddHours(-2));
            File.WriteAllText(recent, Packet(0, "turn/started") + "\n" + Packet(20, "turn/completed") + "\n");
            feed.Read(CancellationToken.None).GetAwaiter().GetResult();
            if (!feed.Loading || !feed.ReadySources.Contains(recent) || feed.ReadySources.Contains(history))
                throw new Exception("Cold loading waits on old captures ahead of recent turns."); checks++;
            feed.Read(CancellationToken.None).GetAwaiter().GetResult();
            if (feed.Loading || !feed.ReadySources.Contains(history)) throw new Exception("Incremental loading did not finish the backlog."); checks++;
            var manyState = new RelayInstallation(Path.Combine(root, "many-relays"), relay, () => null, _ => { });
            var manyDirectory = Path.GetDirectoryName(manyState.Events)!;
            Directory.CreateDirectory(manyDirectory);
            var heavy = Path.Combine(manyDirectory, "events-heavy.jsonl");
            using (var backlog = File.Create(heavy)) backlog.SetLength(12 * 1024 * 1024);
            var archive = Path.Combine(manyDirectory, "events-archive.jsonl");
            File.WriteAllText(archive, Packet(0, "turn/started") + "\n");
            File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddHours(-1));
            var activePaths = Enumerable.Range(0, 20).Select(index => Path.Combine(manyDirectory, $"events-active-{index:D2}.jsonl")).ToArray();
            var manyEpoch = DateTimeOffset.UtcNow;
            string MultiPacket(string path, bool done) => JsonSerializer.Serialize(new
            {
                at = manyEpoch.AddMilliseconds(done ? 500 : 0),
                data = new { kind = "native_protocol", method = done ? "turn/completed" : "turn/started",
                    thread = Path.GetFileNameWithoutExtension(path), turn = "turn", status = done ? "completed" : "inProgress" }
            }) + "\n";
            foreach (var path in activePaths)
            {
                File.WriteAllText(path, MultiPacket(path, false));
                File.SetLastWriteTimeUtc(path, manyEpoch.UtcDateTime.AddSeconds(-1));
            }
            File.SetLastWriteTimeUtc(heavy, manyEpoch.UtcDateTime);
            var manyStats = new DiagnosticStatistics();
            var manyFeed = new DiagnosticEventFeed(manyState, manyStats);
            if (!manyFeed.Read(CancellationToken.None).GetAwaiter().GetResult() || !manyFeed.Loading ||
                activePaths.Any(path => !manyFeed.ReadySources.Contains(path)) || manyFeed.ReadySources.Contains(heavy) ||
                manyFeed.ReadySources.Contains(archive) || manyStats.Snapshot(manyEpoch.AddSeconds(1), manyFeed.ReadySources).Count != 20)
                throw new Exception("An active relay beyond the old limit was lost or blocked behind a large capture."); checks++;
            var lastActive = activePaths[^1];
            File.AppendAllText(lastActive, MultiPacket(lastActive, true));
            if (!manyFeed.Read(CancellationToken.None).GetAwaiter().GetResult() || !manyFeed.Loading ||
                manyStats.Snapshot(manyEpoch.AddSeconds(1), manyFeed.ReadySources)
                    .Single(chat => chat.Id == Path.GetFileNameWithoutExtension(lastActive)).Turns.Single().Running)
                throw new Exception("The viewer did not publish new records from a ready source while another was loading."); checks++;
            string Texts(DependencyObject node) => string.Join("\n", All(node).OfType<TextBlock>().Select(t => t.Text));
            if (window.Title != "Diagnostic Relay" || System.Text.RegularExpressions.Regex.IsMatch(Texts(window), "[가-힣]")) throw new Exception("English diagnostics contains fixed Korean text."); checks++;
            var sessions = All(window).OfType<ListBox>().Single(b => b.Name == "DiagnosticSessions");
            sessions.SelectedItem = sessions.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, "chat-b"));
            var board = All(window).OfType<DiagnosticStatisticsView>().Single();
            if (board.SelectedChat != "chat-b") throw new Exception("Chat selection did not change the visible turns."); checks++;
            if (!Texts((ListBoxItem)sessions.SelectedItem).Contains("Chat title unavailable") ||
                ButtonNamed("DiagnosticOpenChat").IsEnabled) throw new Exception("An unmatched capture used its UUID as the title or enabled chat navigation."); checks++;
            sessions.SelectedItem = sessions.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, "chat-a"));
            var selected = sessions.SelectedItem;
            var turn = All(board).OfType<Border>().First(b => b.Name == "DiagnosticTurnRow");
            board.Render(capturedSnapshot, id => nativeTitles.TryGetValue(id, out var title) ? title : Loc.T("diagnostics.stats.title_unavailable"), nativeTitles.ContainsKey);
            if (!Texts((ListBoxItem)selected).Contains("Saved Codex title")) throw new Exception("The inspector did not render the saved Codex title."); checks++;
            FrameworkElement TurnControl(DependencyObject row, string name) => All(row).OfType<FrameworkElement>().Single(element => element.Name == name);
            bool HoverContains(FrameworkElement control, string value) => control.ToolTip is TextBlock tip && tip.Text.Contains(value, StringComparison.Ordinal);
            System.Windows.Shapes.Path[] Bolts(FrameworkElement speed) => All(speed).OfType<System.Windows.Shapes.Path>().ToArray();
            var standard = TurnControl(turn, "DiagnosticTurnSpeed");
            var fastRow = All(board).OfType<Border>().Last(b => b.Name == "DiagnosticTurnRow");
            var fast = TurnControl(fastRow, "DiagnosticTurnSpeed");
            if (Bolts(standard) is not [{ Fill: null }] || !HoverContains(standard, "Standard") ||
                Bolts(fast) is not [{ Fill: not null }] || !HoverContains(fast, "Fast") || !HoverContains(fast, "Response tier · default"))
                throw new Exception("Standard and Fast must show distinct bolts and preserve the recorded request and response tiers."); checks++;
            if (TurnControl(fastRow, "DiagnosticTurnModel") is not TextBlock { Text: "gpt-6.1-sol" } ||
                TurnControl(fastRow, "DiagnosticTurnEffort") is not TextBlock { Text: "high" } ||
                TurnControl(fastRow, "DiagnosticTurnTokens") is not TextBlock { Text: "120 tokens total" } tokens ||
                TurnControl(fastRow, "DiagnosticTurnTokenBreakdown") is not TextBlock { Text: "In 100 · Out 20" } ||
                !HoverContains(tokens, "100 in · 20 out · 80 cached") ||
                TurnControl(turn, "DiagnosticTurnTokens") is not TextBlock { Text: "— tokens total" } ||
                TurnControl(turn, "DiagnosticTurnTokenBreakdown") is not TextBlock { Text: "In — · Out —" })
                throw new Exception("A turn must show its recorded model, reasoning, input, output and total without implying missing usage was zero."); checks++;
            if (TurnControl(fastRow, "DiagnosticTurnTiming") is not TextBlock { Text: "TTFT 1.0s · Avg TPS 2.0" })
                throw new Exception("Turn TPS must use the observed output and the full elapsed turn."); checks++;
            if (!DiagnosticModelBadge.IsHuggingFace("https://router.huggingface.co/v1") ||
                DiagnosticModelBadge.IsHuggingFace("https://huggingface.co.example.invalid/v1") ||
                DiagnosticModelBadge.IsHuggingFace("https://example.invalid/huggingface.co"))
                throw new Exception("Hugging Face branding was assigned to an unrelated provider."); checks++;
            if (!ReferenceEquals(selected, sessions.SelectedItem) || !ReferenceEquals(turn, All(board).OfType<Border>().First(b => b.Name == "DiagnosticTurnRow"))) throw new Exception("A live refresh reset chat selection or turn rows."); checks++;
            if (DiagnosticStatisticsView.Duration(11900) != "11.9s" || DiagnosticStatisticsView.Duration(70000) != "1m 10s" ||
                DiagnosticStatisticsView.Duration(3670000) != "1h 1m 10s") throw new Exception("Elapsed duration formatting changed."); checks++;
            var ordering = new Dictionary<string, NativeHistoryThreads.SidebarEntry>
            {
                ["chat-a"] = new("project", "Native project", 0, int.MaxValue, 0, 300),
                ["chat-b"] = new("project", "Native project", 0, 0, 1, 100)
            };
            board.Render(capturedSnapshot, id => id, _ => true, ordering);
            if (!Equals(sessions.Items.OfType<ListBoxItem>().First(item => item.Tag != null).Tag, "chat-b") ||
                !ReferenceEquals(selected, sessions.SelectedItem) || !Texts(sessions).Contains("Native project"))
                throw new Exception("Sidebar grouping, pin ordering or stable selection failed."); checks++;
            var spinner = All((ListBoxItem)sessions.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, "chat-b")))
                .OfType<System.Windows.Shapes.Ellipse>().Single(x => x.Name == "DiagnosticChatSpinner");
            if (spinner.Visibility != Visibility.Visible) throw new Exception("A live chat has no spinner."); checks++;
            sessions.SelectedItem = sessions.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, "chat-b"));
            var turnSpinner = All(board).OfType<System.Windows.Shapes.Ellipse>().Single(x => x.Name == "DiagnosticTurnSpinner");
            var ultraFast = TurnControl(board, "DiagnosticTurnSpeed");
            if (Bolts(ultraFast) is not [{ Fill: not null }, { Fill: not null } front] ||
                Canvas.GetLeft(front) is not 4 || !HoverContains(ultraFast, "UltraFast"))
                throw new Exception("UltraFast must show two overlapping filled bolts."); checks++;
            if (TurnControl(board, "DiagnosticTurnEffort") is not TextBlock { Text: "Ultra", FontWeight: var weight } ultra ||
                weight != FontWeights.SemiBold || !Equals(ultra.Foreground, Brushes.DarkViolet) || !HoverContains(ultra, "Effort sent to provider · xhigh"))
                throw new Exception("Ultra reasoning is not distinct from the speed or provider wire effort."); checks++;
            if (turnSpinner.Visibility != Visibility.Visible ||
                Grid.GetColumn(turnSpinner) >= Grid.GetColumn(TurnControl(board, "DiagnosticTurnNumber")) || Texts(board).Contains("Running"))
                throw new Exception("The running turn must show a leading spinner without inline status text."); checks++;
            var liveItem = (ListBoxItem)sessions.SelectedItem;
            var stoppedLabel = Texts((ListBoxItem)selected);
            board.UpdateLiveElapsed(100);
            var firstTenth = Texts(liveItem);
            board.UpdateLiveElapsed(200);
            if (firstTenth == Texts(liveItem) || stoppedLabel != Texts((ListBoxItem)selected))
                throw new Exception("Tenths must update active time without refreshing inactive rows."); checks++;
            board.UpdateLiveElapsed(6000);
            var expiredLabel = Texts(liveItem);
            board.UpdateLiveElapsed(6100);
            if (expiredLabel != Texts(liveItem) || turnSpinner.Visibility != Visibility.Collapsed ||
                DiagnosticStatisticsView.Duration(70100, true) != "1m 10.1s")
                throw new Exception("Elapsed projection outlived source freshness or lost tenths after a minute."); checks++;
            var liveChat = capturedSnapshot.Single(chat => chat.Id == "chat-b");
            var liveTurn = liveChat.Turns.Single() with { ElapsedMs = 1000, Output = 100, LiveRemainingMs = 2000 };
            void PublishLiveTurn(DiagnosticTurn updated) => board.Render(
                capturedSnapshot.Select(chat => chat.Id == liveChat.Id ? liveChat with { Turns = [updated] } : chat).ToArray(), id => id, _ => true, ordering);
            var liveTiming = (TextBlock)TurnControl(board, "DiagnosticTurnTiming");
            if (liveTiming.Text != "TTFT — · Avg TPS —") throw new Exception("Live TPS appeared before output usage was observed.");
            PublishLiveTurn(liveTurn);
            board.UpdateLiveElapsed(0);
            if (liveTiming.Text != "TTFT — · Avg TPS 100.0") throw new Exception("Live TPS did not use the latest measured output.");
            board.UpdateLiveElapsed(1000);
            if (liveTiming.Text != "TTFT — · Avg TPS 50.0") throw new Exception("Live TPS did not account for time between usage reports.");
            PublishLiveTurn(liveTurn with { Output = 160 });
            board.UpdateLiveElapsed(1000);
            if (liveTiming.Text != "TTFT — · Avg TPS 80.0") throw new Exception("Live TPS did not update on a new usage report.");
            board.UpdateLiveElapsed(6000);
            var frozenTps = liveTiming.Text;
            board.UpdateLiveElapsed(6100);
            if (frozenTps != "TTFT — · Avg TPS 53.3" || liveTiming.Text != frozenTps)
                throw new Exception("Live TPS outlived source freshness."); checks++;
            var timingBoard = new DiagnosticStatisticsView(new Burn0Theme(false));
            var timingSize = new Size(508, 420);
            void LayoutTiming()
            {
                timingBoard.Measure(timingSize);
                timingBoard.Arrange(new Rect(timingSize));
                timingBoard.UpdateLayout();
            }
            double[] TimingPositions()
            {
                LayoutTiming();
                var row = All(timingBoard).OfType<Border>().Single(border => border.Name == "DiagnosticTurnRow");
                double Left(FrameworkElement element) => element.TranslatePoint(new Point(), row).X;
                double Right(FrameworkElement element) => element.TranslatePoint(new Point(element.ActualWidth, 0), row).X;
                var number = TurnControl(row, "DiagnosticTurnNumber");
                var time = TurnControl(row, "DiagnosticTurnElapsed");
                var speed = TurnControl(row, "DiagnosticTurnSpeed");
                var model = TurnControl(row, "DiagnosticTurnModel");
                var effort = TurnControl(row, "DiagnosticTurnEffort");
                var total = TurnControl(row, "DiagnosticTurnTokens");
                var metrics = TurnControl(row, "DiagnosticTurnTiming");
                var gauge = All(row).OfType<DiagnosticStripeGauge>().Single();
                if (Right(number) > Left(time) + 1 || Right(time) > Left(speed) + 1 ||
                    Right(speed) > Left(model) + 1 || Right(model) > Left(effort) + 1 || Right(effort) > Left(total) + 1 ||
                    Right(metrics) > Left(gauge) + 1 || model.ActualWidth <= 0)
                    throw new Exception("Turn timer or adjacent content overlaps at the minimum window width.");
                return [Left(speed), Left(model), Left(effort), Left(total), Left(gauge)];
            }
            var clockTurn = liveTurn with { Input = 285500, Output = 4200, TotalTokens = 289700, FirstTextMs = 2300 };
            foreach (var (startMs, before, after) in new[]
            {
                (9900d, "9.9s", "10.1s"), (59900d, "59.9s", "1m 0.1s"),
                (3599900d, "59m 59.9s", "1h 0m 0.1s"), (359999900d, "99h 59m 59.9s", "100h 0m 0.1s")
            })
            {
                timingBoard.Render([liveChat with { Turns = [clockTurn with { ElapsedMs = startMs }] }], id => id);
                var clock = (TextBlock)TurnControl(timingBoard, "DiagnosticTurnElapsed");
                timingBoard.UpdateLiveElapsed(0);
                var positions = TimingPositions();
                if (clock.Text != before) throw new Exception("The test did not start before the timer boundary.");
                timingBoard.UpdateLiveElapsed(200);
                if (clock.Text != after || !TimingPositions().SequenceEqual(positions))
                    throw new Exception("The model, effort, tokens or gauge moved after a timer digit changed.");
                timingBoard.UpdateLiveElapsed(2000);
                if (!TimingPositions().SequenceEqual(positions))
                    throw new Exception("Stopping the timer or hiding the spinner moved the turn contents.");
            }
            checks++;
            sessions.SelectedItem = selected;
            board.Render(statistics.Snapshot(DateTimeOffset.UtcNow), id => id, id => id == "chat-a");
            All(board).OfType<Button>().Single(b => b.Name == "DiagnosticOpenChat").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!openedChats.SequenceEqual(new[] { "chat-a" })) throw new Exception("Open in Codex did not retain the exact selected chat ID."); checks++;
            if (sessions.Items.OfType<ListBoxItem>().Any(item => item.Content is not Grid row || row.Height > 36)) throw new Exception("A chat occupies more than one compact row."); checks++;
            if (!All(turn).OfType<TextBlock>().Any(label => label.ToolTip is TextBlock tip && tip.Text.Length > 0) || All(board).OfType<Expander>().Any()) throw new Exception("Timing details must be concise hover content."); checks++;
            if (All(window).OfType<Expander>().Single(e => e.Name == "DiagnosticRawEvents").IsExpanded) throw new Exception("Raw logs should start collapsed."); checks++;
            window.Close();
            var modeless = new DiagnosticRelayWindow(owner, native, state, relayExecutable: relay, statistics: StatisticsContracts.Fixture()) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowInTaskbar = false };
            modeless.OpenModeless();
            if (!IsWindowEnabled(new System.Windows.Interop.WindowInteropHelper(owner).Handle) || !modeless.IsVisible || modeless.Owner != null) throw new Exception("The analyzer blocked Switch or retained an always-above owner relationship."); checks++;
            modeless.UpdateLayout();
            var settings = All(modeless).OfType<Expander>().Single(e => e.Name == "DiagnosticSetup");
            var disclosure = (ToggleButton)settings.Template.FindName("DisclosureHeader", settings);
            disclosure.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            if (!settings.IsExpanded || ((ContentPresenter)settings.Template.FindName("DisclosureContent", settings)).Visibility != Visibility.Visible) throw new Exception("The themed disclosure did not expand."); checks++;
            disclosure.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            if (settings.IsExpanded) throw new Exception("The themed disclosure did not collapse."); checks++;
            var timeline = All(modeless).OfType<DiagnosticStripeGauge>().Last(g => g.Height == 20);
            var painted = DiagnosticStripeGauge.OverlayFirstText(
                [new(0, 20, DiagnosticPhase.Model), new(20, 30, DiagnosticPhase.Tool), new(30, 100, DiagnosticPhase.Model)],
                [new(5, 25, DiagnosticPhase.FirstText), new(45, 60, DiagnosticPhase.FirstText)]);
            if (painted.Count(p => p.Phase == DiagnosticPhase.FirstText) != 2 ||
                !painted.Any(p => p is { StartMs: 20, EndMs: 30, Phase: DiagnosticPhase.Tool }) ||
                !painted.Any(p => p is { StartMs: 45, EndMs: 60, Phase: DiagnosticPhase.FirstText }))
                throw new Exception("First-text intervals did not preserve individual calls and tool timing."); checks++;
            var ttftDetail = timeline.DetailAt(timeline.ActualWidth * .08);
            if (ttftDetail == null || !ttftDetail.Contains("TTFT") || !ttftDetail.Contains("950 ms")) throw new Exception("The pointer did not find the measured first-text band."); checks++;
            var toolDetail = timeline.DetailAt(timeline.ActualWidth * .43);
            if (toolDetail == null || !toolDetail.StartsWith("Tools", StringComparison.Ordinal) || !toolDetail.Contains("commandExecution") || !toolDetail.Contains("mcpToolCall")) throw new Exception("The pointer did not find both active tools."); checks++;
            timeline.PointAt(timeline.ActualWidth * .43);
            if (!timeline.HoverOpen) throw new Exception("Gauge hover did not show the popup immediately."); checks++;
            timeline.PointAt(null);
            if (timeline.HoverOpen) throw new Exception("The gauge popup remained open after the pointer left."); checks++;
            modeless.Close();
            var sidebarBoard = new DiagnosticStatisticsView(new Burn0Theme(false));
            var seed = capturedSnapshot.Single(chat => chat.Id == "chat-a").Turns.First();
            DiagnosticChat Captured(string id) => new(id, [seed with { Key = "sidebar:" + id, Thread = id }], seed.Shares);
            string SidebarTitle(string id) => workspaceSidebar.GetValueOrDefault(id)?.Title ?? Loc.T("diagnostics.stats.title_unavailable");
            var grouped = new[] { "child-nested", "child-scan", "native-project", "main-saved", "attached-peer", "unmatched" }.Select(Captured).ToArray();
            sidebarBoard.Render(grouped, SidebarTitle, workspaceSidebar.ContainsKey, workspaceSidebar);
            var tree = All(sidebarBoard).OfType<ListBox>().Single();
            ListBoxItem ChatItem(string id) => tree.Items.OfType<ListBoxItem>().Single(item => Equals(item.Tag, id));
            if (!tree.Items.OfType<ListBoxItem>().Select(item => item.Tag).OfType<string>()
                .SequenceEqual(new[] { "native-project", "main-saved", "child-scan", "child-nested", "attached-peer", "unmatched" }))
                throw new Exception("Native pin order or project parent-child order was lost."); checks++;
            var childItem = ChatItem("child-scan");
            var childMarker = TurnControl(childItem, "DiagnosticSubagentMarker");
            var nestedMarker = TurnControl(ChatItem("child-nested"), "DiagnosticSubagentMarker");
            if (childMarker.Visibility != Visibility.Visible || nestedMarker.Visibility != Visibility.Visible ||
                childMarker.Parent is not DockPanel { Margin.Left: 10 } || nestedMarker.Parent is not DockPanel { Margin.Left: 20 } ||
                TurnControl(ChatItem("attached-peer"), "DiagnosticSubagentMarker").Visibility != Visibility.Collapsed ||
                !Texts(childItem).Contains("Scout", StringComparison.Ordinal) || !Texts(ChatItem("child-nested")).Contains("reviewer", StringComparison.Ordinal))
                throw new Exception("Subagent markers, indentation or native labels do not reflect the recorded lineage."); checks++;
            tree.SelectedItem = childItem;
            if (TurnControl(sidebarBoard, "DiagnosticChatAffiliation") is not TextBlock { Text: "Subagent of Dashboard planning", Visibility: Visibility.Visible })
                throw new Exception("The selected subagent has no parent context."); checks++;
            sidebarBoard.Render(grouped.Where(chat => chat.Id != "main-saved").ToArray(), SidebarTitle, workspaceSidebar.ContainsKey, workspaceSidebar);
            if (!ReferenceEquals(tree.SelectedItem, childItem) ||
                !tree.Items.OfType<ListBoxItem>().Any(item => item.Tag == null && !item.IsEnabled && item.Content is TextBlock { Text: "Dashboard planning" }))
                throw new Exception("An uncaptured parent did not retain navigation-safe context and child selection."); checks++;
            tree.SelectedItem = ChatItem("unmatched");
            if (All(sidebarBoard).OfType<Button>().Single(button => button.Name == "DiagnosticOpenChat").IsEnabled)
                throw new Exception("An unmatched row gained native navigation when agent grouping was enabled."); checks++;
            var refreshedSidebar = workspaceSidebar.ToDictionary(pair => pair.Key, pair => pair.Value with { PinnedRank = int.MaxValue });
            refreshedSidebar["attached-peer"] = refreshedSidebar["attached-peer"] with { ProjectRank = 9 };
            sidebarBoard.Render(grouped, SidebarTitle, workspaceSidebar.ContainsKey, refreshedSidebar);
            if (!tree.Items.OfType<ListBoxItem>().Select(item => item.Tag).OfType<string>()
                .SequenceEqual(new[] { "main-saved", "child-scan", "child-nested", "attached-peer", "native-project", "unmatched" }))
                throw new Exception("Metadata refreshed in separate batches split a single project into multiple sections."); checks++;
            var images = new List<string>();
            foreach (var scenario in new[] { (Width:1000, Height:670, Dark:false), (Width:560, Height:540, Dark:false), (Width:1000, Height:670, Dark:true) })
            {
                var palette = new Burn0Theme(scenario.Dark);
                var preview = new DiagnosticRelayWindow(owner, native, state, relayExecutable: relay, theme: palette, statistics: StatisticsContracts.Fixture());
                var view = All(preview).OfType<DiagnosticStatisticsView>().Single();
                view.Render(StatisticsContracts.Fixture().Snapshot(DateTimeOffset.UtcNow), id => id switch
                {
                    "chat-a" => "Retry investigation", "chat-b" => "Tool execution", _ => "Completed response"
                }, _ => true, ordering);
                var list = All(preview).OfType<ListBox>().Single(b => b.Name == "DiagnosticSessions"); list.SelectedItem = list.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, "chat-a"));
                if (scenario.Width == 560) All(preview).OfType<Expander>().Single(e => e.Name == "DiagnosticSetup").IsExpanded = true;
                var surface = (Grid)preview.Content;
                surface.Measure(new Size(scenario.Width, scenario.Height)); surface.Arrange(new Rect(0, 0, scenario.Width, scenario.Height)); surface.UpdateLayout();
                if (surface.ActualWidth <= 0 || All(preview).OfType<DiagnosticStripeGauge>().Any(g => double.IsNaN(g.ActualWidth))) throw new Exception("Statistics layout failed.");
                foreach (var row in All(view).OfType<Border>().Where(b => b.Name == "DiagnosticTurnRow"))
                {
                    double Left(FrameworkElement element) => element.TranslatePoint(new Point(), row).X;
                    var speed = TurnControl(row, "DiagnosticTurnSpeed");
                    var model = TurnControl(row, "DiagnosticTurnModel");
                    var effort = TurnControl(row, "DiagnosticTurnEffort");
                    var total = TurnControl(row, "DiagnosticTurnTokens");
                    var breakdown = TurnControl(row, "DiagnosticTurnTokenBreakdown");
                    if (Left(speed) >= Left(model) || Left(model) + model.ActualWidth > Left(effort) ||
                        Left(effort) + effort.ActualWidth > Left(total) ||
                        Math.Abs(Left(total) + total.ActualWidth - (row.ActualWidth - 4)) > 1 ||
                        Math.Abs(Left(breakdown) + breakdown.ActualWidth - (row.ActualWidth - 4)) > 1 ||
                        breakdown.TranslatePoint(new Point(), row).Y <= total.TranslatePoint(new Point(), row).Y)
                        throw new Exception("Turn metadata or total lost its horizontal position in the rendered inspector.");
                }
                var scale = All(view).OfType<DiagnosticStripeGauge>().Last(g => g.Height == 20);
                scale.PointAt(scale.ActualWidth * .59); surface.UpdateLayout();
                var image = new RenderTargetBitmap(scenario.Width, scenario.Height, 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual(); using (var drawing = background.RenderOpen()) drawing.DrawRectangle(palette.Color("canvas"), null, new Rect(0, 0, scenario.Width, scenario.Height));
                image.Render(background); image.Render(surface);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                var path = Path.Combine(root, $"statistics-{scenario.Width}-{scenario.Dark}.png"); using (var file = File.Create(path)) encoder.Save(file);
                images.Add(path); preview.Close(); checks++;
            }
            foreach (var language in new[] { "en", "ko", "ja", "zh-CN", "zh-TW", "es", "fr", "de", "pt-BR" })
            {
                Loc.SetLanguage(language);
                var localized = new DiagnosticRelayWindow(owner, native, state, relayExecutable: relay, statistics: StatisticsContracts.Fixture());
                var surface = (Grid)localized.Content; surface.Measure(new Size(780, 540)); surface.Arrange(new Rect(0, 0, 780, 540)); surface.UpdateLayout();
                if (localized.Title != Loc.T("diagnostics.title") || Texts(localized).Contains("diagnostics.")) throw new Exception("A diagnostic label did not resolve: " + language);
                localized.Close(); checks++;
            }
            Console.WriteLine(JsonSerializer.Serialize(new { passed = checks, scope = "Measured interval partitions, token deduplication, real session/turn controls, live refresh state, nine locales and narrow/light/dark component renders; fictional data", images }));
            owner.Close(); application.Shutdown();
        }
        catch { Directory.Delete(root, true); throw; }
    }
}
