using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;

// --scripted assistant: no board and no AI. It calls the app as the program of an assistant does, over the real pipe, and
// the demo board gives the signals. The answers of the person are real clicks.

internal static partial class HeadlessBench
{
    private static void RunAssistantRow(Window main, DaqifiViewModel shell)
    {
        const string row = "ASSISTANT";
        var sawError = false;
        var link = AssistantLink.ToThisApp(() => "Claude");
        try
        {
            // INV-AI-1
            var closed = Ask("get_app_status");
            shell.IsAppSettingsOpen = true;
            PumpFor(TimeSpan.FromMilliseconds(500));
            Step(1, row, "off-at-first", closed.Error == AssistantLink.NotRunning && !shell.Assistant.IsAllowed, closed.Error ?? "it answered", Capture(main, "assistant-0-off"));

            shell.Assistant.IsAllowed = true;
            PumpFor(TimeSpan.FromMilliseconds(500));
            Capture(main, "assistant-1-settings");
            PumpUntil(() => Ask("get_app_status").Error is null, TimeSpan.FromSeconds(10));
            shell.CloseDrawers();
            var bar = main.FindControl<AssistantBar>("AssistantBar")!;
            var card = main.FindControl<AssistantQuestionCard>("AssistantQuestion")!;
            Step(1, row, "bar", PumpUntil(() => bar.IsVisible, TimeSpan.FromSeconds(5)) && shell.Assistant.Headline == "Claude is connected", $"the bar says: {shell.Assistant.Headline}", null);

            // A test without outputs needs no question.
            var demo = Work("connect_demo_board");
            var run = Work("run_test", """{"name":"Supply","channels":["AI0","AI3"],"durationSeconds":2,"limits":[{"channel":"AI0","low":0,"high":3}]}""");
            var test = run.Value?.GetProperty("result").GetProperty("test").GetProperty("verdict").GetString();
            var recording = run.Value?.GetProperty("result").GetProperty("recording").GetProperty("recordingId").GetInt32() ?? -1;
            PumpUntil(() => shell.DbLogger.Lab.Test.Verdict is not null, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromMilliseconds(500));
            Step(1, row, "test", State(demo) == "done" && State(run) == "done" && test == "fail" && shell.DbLogger.Lab.Test is { IsFail: true, Name: "Supply" },
                $"the assistant got '{test}', and Logged Data shows {shell.DbLogger.Lab.Test.VerdictText} for {shell.DbLogger.Lab.Test.Name}", Capture(main, "assistant-2-test"));

            // A name that an input gets during a live view is the name in the recording, and the samples of the view keep the old one.
            Work("start_live_view");
            Work("label_channel", """{"channel":"AI3","name":"Supply voltage"}""");
            var named = Work("run_test", """{"name":"Named","channels":["Supply voltage"],"durationSeconds":2,"limits":[{"channel":"Supply voltage","low":-50,"high":50}]}""");
            Work("stop_live_view");
            Step(1, row, "named-in-live-view", State(named) == "done" && named.Value?.GetProperty("result").GetProperty("test").GetProperty("verdict").GetString() == "pass", Message(named), null);

            // INV-AI-8: what it reads is what the board sent.
            var measured = Ask("measure_recording", $$"""{"recordingId":{{recording}},"channels":["AI0"]}""").Value?.GetProperty("channels")[0];
            var curve = Ask("get_recording_samples", $$"""{"recordingId":{{recording}},"channel":"AI0","mostPoints":20}""").Value;
            var low = curve?.GetProperty("points").EnumerateArray().Min(p => p.GetProperty("minimum").GetDouble());
            Step(1, row, "read", measured?.GetProperty("samples").GetInt64() == curve?.GetProperty("samples").GetInt64() && measured?.GetProperty("minimum").GetDouble() == low,
                $"{measured?.GetProperty("samples")} samples, lowest {low} V, the same in both tools", null);

            // Outputs: an input is refused, a NO does nothing, a YES does the steps of the question.
            var pin = shell.ConnectedDevices[0].DataChannels.OfType<DigitalChannel>().First();
            const string steps = """{"name":"Relay","channels":["AI0"],"durationSeconds":3,"outputSteps":[{"atSeconds":0.5,"output":"DIO0","level":"high"},{"atSeconds":1.5,"output":"DIO0","level":"low"}],"levelsAfter":[{"output":"DIO0","level":"high"}]}""";
            var onInput = Work("run_test", steps);
            Step(1, row, "input-stays-input", State(onInput) == "failed" && !pin.IsOutput, Message(onInput), null);
            pin.IsOutput = true;
            var waits = Ask("run_test", steps);
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            PumpFor(TimeSpan.FromMilliseconds(300));
            var question = Capture(main, "assistant-3-question");
            var shown = shell.Assistant.Question?.Lines ?? [];
            Click(main, card.FindControl<Button>("No")!);
            var declined = Finish(waits);
            Step(1, row, "no", State(waits) == "waiting_for_user" && State(declined) == "declined" && !pin.IsDigitalOn && !shell.IsRecording && shown.Count == 4,
                $"the question had: {string.Join(" / ", shown)}", question);

            waits = Ask("run_test", steps);
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            Click(main, card.FindControl<Button>("Yes")!);
            var sawHigh = PumpUntil(() => pin.IsDigitalOn && shell.IsRecording, TimeSpan.FromSeconds(10));
            var ran = Finish(waits);
            var marks = Ask("get_recording", $$"""{"recordingId":{{ran.Value?.GetProperty("result").GetProperty("recording").GetProperty("recordingId")}}}""").Value?.GetProperty("marks").GetArrayLength();
            var confirmed = ran.Value?.GetProperty("result").GetProperty("outputs").EnumerateArray().Count(o => o.GetProperty("isConfirmed").GetBoolean()
                && o.TryGetProperty("seenAtSeconds", out var seen) && seen.ValueKind == JsonValueKind.Number && seen.GetDouble() > o.GetProperty("sentAtSeconds").GetDouble() - 0.1);
            Step(1, row, "yes", sawHigh && State(ran) == "done" && marks == 2 && confirmed == 2 && pin.IsDigitalOn, $"the board confirmed {confirmed} steps of {ran.Value?.GetProperty("result").GetProperty("outputs")}, {marks} marks in the recording, and DIO0 has the level for after the test", null);

            // INV-AI-12: a level that is too short to read back is refused, and one that something else replaced is no pass.
            var quick = Work("run_test", """{"name":"Quick","channels":["AI0"],"durationSeconds":2,"outputSteps":[{"atSeconds":0.5,"output":"DIO0","level":"high"},{"atSeconds":0.6,"output":"DIO0","level":"low"}]}""");
            Step(1, row, "too-quick", State(quick) == "failed" && Message(quick).Contains("must hold for 1 s", StringComparison.Ordinal), Message(quick), null);
            pin.IsDigitalOn = false;
            waits = Ask("run_test", """{"name":"Replaced","channels":["AI0"],"durationSeconds":3,"outputSteps":[{"atSeconds":0.5,"output":"DIO0","level":"high"}],"limits":[{"channel":"AI0","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            pin.PropertyChanged += SwitchBack;
            Click(main, card.FindControl<Button>("Yes")!);
            var replaced = Finish(waits);
            pin.PropertyChanged -= SwitchBack;
            PumpUntil(() => shell.DbLogger.Lab.Test is { Verdict: not null, Name: "Replaced" }, TimeSpan.FromSeconds(10));
            var keptReplaced = LoggingManager.Instance.LoggingSessions.FirstOrDefault(s => s.Name == "Replaced")?.TestEndedEarly;
            var replacedResult = replaced.Value is { } r && r.TryGetProperty("result", out var ofReplaced) ? ofReplaced : default;
            Step(1, row, "replaced-step", State(replaced) == "failed" && replacedResult.ValueKind == JsonValueKind.Object
                && replacedResult.GetProperty("test").GetProperty("verdict").GetString() == "incomplete" && keptReplaced is { Length: > 0 } && shell.DbLogger.Lab.Test is { IsIncomplete: true, Name: "Replaced" },
                $"{Message(replaced)} The recording keeps: {keptReplaced}", null);

            // INV-AI-5: a recording of the person.
            shell.IsRecording = true;
            PumpUntil(() => shell.IsRecording && !shell.IsStartingRun && !shell.IsWaitingForFirstSample, TimeSpan.FromSeconds(10));
            waits = Ask("stop_recording");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            // INV-AI-4: STOP works during a question, and the recording of the person goes on.
            Click(main, bar.GetVisualDescendants().OfType<Button>().Single());
            PumpUntil(() => !card.IsVisible, TimeSpan.FromSeconds(5));
            Step(1, row, "stop-keeps-persons-recording", State(waits) == "waiting_for_user" && shell.IsRecording && !shell.Assistant.IsAllowed && !card.IsVisible,
                "STOP during the question closed it, and the recording went on", Capture(main, "assistant-4-stopped"));
            shell.IsRecording = false;
            PumpUntil(() => !LoggingManager.Instance.IsRecording, TimeSpan.FromSeconds(10));

            // INV-AI-4: STOP in the middle of a test.
            pin.IsDigitalOn = false;
            shell.Assistant.IsAllowed = true;
            PumpUntil(() => Ask("get_app_status").Error is null, TimeSpan.FromSeconds(10));
            var before = LoggingManager.Instance.LoggingSessions.Count;
            waits = Ask("run_test", """{"name":"Long","channels":["AI0"],"durationSeconds":60,"outputSteps":[{"atSeconds":0.3,"output":"DIO0","level":"high"}],"limits":[{"channel":"AI0","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            Click(main, card.FindControl<Button>("Yes")!);
            sawHigh = PumpUntil(() => pin.IsDigitalOn && shell.IsRecording, TimeSpan.FromSeconds(10));
            // What the recording says when the app ends now, without a word.
            PumpUntil(() => LoggingManager.Instance.Session?.TestEndedEarly is not null, TimeSpan.FromSeconds(5));
            var ifTheAppEnds = LoggingManager.Instance.Session?.TestEndedEarly;
            shell.Assistant.StopAssistantCommand.Execute(null);
            var isLow = !pin.IsDigitalOn;
            var saved = PumpUntil(() => LoggingManager.Instance.LoggingSessions.Count == before + 1, TimeSpan.FromSeconds(10));
            var after = Ask("get_app_status");
            Step(1, row, "stop-in-a-test", sawHigh && isLow && !shell.IsRecording && saved && after.Error is not null
                && ifTheAppEnds?.Contains("app closed", StringComparison.Ordinal) == true,
                "the output was LOW at once, the recording is saved, and the assistant cannot connect", null);

            // INV-AI-9: each value was good, and a part of a test is no pass. Also when the person opens it again.
            shell.Assistant.IsAllowed = true;
            PumpUntil(() => Ask("get_app_status").Error is null, TimeSpan.FromSeconds(10));
            var stopped = LoggingManager.Instance.LoggingSessions.Single(s => s.Name == "Long");
            PumpUntil(() => stopped.TestEndedEarly?.Contains("STOP", StringComparison.Ordinal) == true, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromMilliseconds(500));
            Ask("show_recording", $$"""{"recordingId":{{stopped.ID}}}""");
            shell.DbLogger.Lab.IsOpen = true;
            PumpUntil(() => shell.DbLogger.Lab.Test is { Verdict: not null, Name: "Long" }, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromMilliseconds(300));
            Step(1, row, "stopped-is-no-pass", shell.DbLogger.Lab.Test is { IsIncomplete: true, Name: "Long" },
                $"Logged Data shows {shell.DbLogger.Lab.Test.VerdictText}: {shell.DbLogger.Lab.Test.Summary}", Capture(main, "assistant-5-incomplete"));

            // An error of the app after a step: the output and the recording end.
            before = LoggingManager.Instance.LoggingSessions.Count;
            shell.Assistant.Lines.CollectionChanged += FailAtHigh;
            waits = Ask("run_test", """{"name":"Error","channels":["AI0"],"durationSeconds":60,"outputSteps":[{"atSeconds":0.3,"output":"DIO0","level":"high"}],"limits":[{"channel":"AI0","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            Click(main, card.FindControl<Button>("Yes")!);
            var error = Finish(waits);
            shell.Assistant.Lines.CollectionChanged -= FailAtHigh;
            Step(1, row, "error-in-a-test", sawError && State(error) == "failed" && !pin.IsDigitalOn && !shell.IsRecording && shell.Assistant.IsConnected
                && LoggingManager.Instance.LoggingSessions.Count == before + 1, $"{Message(error)} The output is LOW.", null);

            // INV-AI-9: the board of the output goes away, and the board of the input records on.
            var other = new ScriptedDevice("SN-OTHER") { SendsFrames = true };
            var relay = other.AddPwmPin(0);
            ConnectScripted(shell, other);
            relay.IsOutput = true;
            var relayId = Ask("list_channels").Value?.GetProperty("channels").EnumerateArray().Last().GetProperty("id").GetString();
            waits = Ask("run_test", $$"""{"name":"Two boards","channels":["{{LiveId("AI0")}}"],"durationSeconds":60,"outputSteps":[{"atSeconds":0.3,"output":"{{relayId}}","level":"high"}],"limits":[{"channel":"{{LiveId("AI0")}}","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            Click(main, card.FindControl<Button>("Yes")!);
            sawHigh = PumpUntil(() => relay.IsDigitalOn && shell.IsRecording, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromMilliseconds(500));
            other.Drop("The cable is out.");
            var half = Finish(waits);
            var partOf = half.Value is { } h && h.TryGetProperty("result", out var halfResult) ? halfResult : default;
            Step(1, row, "lost-output-board", sawHigh && State(half) == "failed" && shell.ConnectedDevices.Count == 1 && partOf.ValueKind == JsonValueKind.Object
                && partOf.GetProperty("test").GetProperty("verdict").GetString() == "incomplete" && partOf.GetProperty("possiblyStillOn").GetArrayLength() == 1,
                $"{Message(half)} Possibly still on: {(partOf.ValueKind == JsonValueKind.Object ? partOf.GetProperty("possiblyStillOn").GetRawText() : "?")}", null);

            // The board goes away in the middle of a test.
            waits = Ask("run_test", """{"name":"Lost","channels":["AI0"],"durationSeconds":60,"outputSteps":[{"atSeconds":0.3,"output":"DIO0","level":"high"}],"limits":[{"channel":"AI0","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            Click(main, card.FindControl<Button>("Yes")!);
            PumpUntil(() => pin.IsDigitalOn && shell.IsRecording, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromMilliseconds(500));
            shell.DisconnectDeviceCommand.Execute(shell.ConnectedDevices[0]);
            var lost = Finish(waits);
            var found = lost.Value is { } end && end.TryGetProperty("result", out var result) ? result : default;
            Step(1, row, "lost-board", State(lost) == "failed" && found.ValueKind == JsonValueKind.Object && found.GetProperty("test").GetProperty("verdict").GetString() == "incomplete"
                && found.GetProperty("possiblyStillOn").GetArrayLength() == 1,
                $"{Message(lost)} Possibly still on: {(found.ValueKind == JsonValueKind.Object ? found.GetProperty("possiblyStillOn").GetRawText() : "?")}", null);

            // INV-AI-12, as on a real board with the power of its USB port cut: the link stays open, and nothing goes through.
            var (isSilent, isDemo, hidesLevels, endsStream) = (false, true, false, false);
            var levels = new System.Collections.Concurrent.ConcurrentQueue<(bool IsHigh, TimeSpan At)>();
            using var port = ServeSimulatedBoard(() => new Daqifi.Demo.SimulatedBoard.Behaviour(IsDemo: isDemo, IsSilent: isSilent, HidesLevels: hidesLevels, EndsStream: endsStream), TakeLevel);
            ConnectAgain();
            waits = Ask("set_digital_output", """{"output":"DIO0","level":"high"}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            Click(main, card.FindControl<Button>("Yes")!);
            var set = Finish(waits);
            Step(1, row, "board-confirms", State(set) == "done" && Message(set).Contains("confirmed", StringComparison.Ordinal), Message(set), null);

            // INV-AI-4: STOP while a recording of the assistant still starts: the board needs a moment, and nobody knows yet whose it is.
            // No question, so the call waits for the first sample.
            var starts = link.CallAsync("start_recording", JsonDocument.Parse("{}").RootElement, CancellationToken.None);
            var isStarting = PumpUntil(() => shell.IsRecording, TimeSpan.FromSeconds(10)) && shell.IsStartingRun;
            shell.Assistant.StopAssistantCommand.Execute(null);
            PumpUntil(() => starts.IsCompleted && !shell.IsRecording && !shell.IsStartingRun, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(1));
            Step(1, row, "stop-in-a-start", isStarting && !shell.IsRecording && !LoggingManager.Instance.IsRecording,
                isStarting ? $"recording after STOP: {shell.IsRecording}" : "the recording had started before the STOP", null);
            shell.Assistant.IsAllowed = true;
            PumpUntil(() => Ask("get_app_status").Error is null, TimeSpan.FromSeconds(10));

            // The short one ends before the board counts as silent, and its step to LOW is lost.
            foreach (var (name, seconds, off) in new[] { ("silent-board", 5, 3.5), ("silent-board-long", 60, 2.5) })
            {
                ConnectAgain();
                waits = Ask("run_test", $$"""{"name":"{{name}}","channels":["AI0"],"durationSeconds":{{seconds}},"outputSteps":[{"atSeconds":0.3,"output":"DIO0","level":"high"},{"atSeconds":{{off}},"output":"DIO0","level":"low"}],"limits":[{"channel":"AI0","low":-50}]}""");
                PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
                Click(main, card.FindControl<Button>("Yes")!);
                PumpUntil(() => pin.IsDigitalOn && shell.IsRecording, TimeSpan.FromSeconds(10));
                PumpFor(TimeSpan.FromSeconds(1.5));
                var notices = shell.NotificationList.Count;
                isSilent = true;
                var silent = Finish(waits);
                var told = silent.Value is { } s && s.TryGetProperty("result", out var silentResult) ? silentResult : default;
                Step(1, row, name, State(silent) == "failed" && told.ValueKind == JsonValueKind.Object
                    && told.GetProperty("test").GetProperty("verdict").GetString() == "incomplete" && told.GetProperty("possiblyStillOn").GetArrayLength() == 1 && pin.IsLevelUnknown
                    && !told.GetProperty("recording").GetProperty("isComplete").GetBoolean() && shell.NotificationList.Skip(notices).Count(n => n.Message.Contains("Possibly still on: DIO0", StringComparison.Ordinal)) == 1,
                    $"{Message(silent)} Possibly still on: {(told.ValueKind == JsonValueKind.Object ? told.GetProperty("possiblyStillOn").GetRawText() : "?")}", Capture(main, $"assistant-6-{name}"));
            }

            // The board sends its inputs and never its levels. The output must go LOW at the end that the question showed.
            hidesLevels = true;
            ConnectAgain();
            waits = Ask("run_test", """{"name":"Hidden","channels":["AI0"],"durationSeconds":2,"outputSteps":[{"atSeconds":0.5,"output":"DIO0","level":"high"}],"limits":[{"channel":"AI0","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            levels.Clear();
            Click(main, card.FindControl<Button>("Yes")!);
            var hidden = Finish(waits);
            hidesLevels = false;
            var high = levels.SkipWhile(l => !l.IsHigh).Take(2).ToArray();
            var held = high is [var up, { IsHigh: false } down] ? (down.At - up.At).TotalSeconds : double.NaN;
            Step(1, row, "end-in-time", State(hidden) == "failed" && held is > 1.3 and < 1.9, $"DIO0 was HIGH for {held:0.000} s of the 1.5 s. {Message(hidden)}", null);

            // HIGH before and after the end. The board confirmed the step, and then it says no levels any more.
            ConnectAgain();
            waits = Ask("run_test", """{"name":"Stays","channels":["AI0"],"durationSeconds":4,"outputSteps":[{"atSeconds":0.3,"output":"DIO0","level":"high"}],"levelsAfter":[{"output":"DIO0","level":"high"}],"limits":[{"channel":"AI0","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            Click(main, card.FindControl<Button>("Yes")!);
            PumpUntil(() => pin.IsDigitalOn && shell.IsRecording, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(1.5));
            hidesLevels = true;
            var stays = Finish(waits);
            hidesLevels = false;
            var ofStays = stays.Value is { } y && y.TryGetProperty("result", out var staysResult) ? staysResult : default;
            Step(1, row, "stays-high", State(stays) == "failed" && ofStays.ValueKind == JsonValueKind.Object && ofStays.GetProperty("possiblyStillOn").GetArrayLength() == 1
                && ofStays.GetProperty("outputs")[0].GetProperty("isConfirmed").GetBoolean() && ofStays.GetProperty("test").GetProperty("verdict").GetString() == "incomplete"
                && !ofStays.GetProperty("recording").GetProperty("isComplete").GetBoolean() && pin.IsLevelUnknown && levels.Last().IsHigh, Message(stays), null);

            // Another program ends the stream. The live view was on before the test, and the board still answers: it is LOW.
            ConnectAgain();
            Work("start_live_view");
            waits = Ask("run_test", """{"name":"Ended","channels":["AI0"],"durationSeconds":60,"outputSteps":[{"atSeconds":0.3,"output":"DIO0","level":"high"}],"limits":[{"channel":"AI0","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            var wasLive = shell.IsPreviewing;
            Click(main, card.FindControl<Button>("Yes")!);
            PumpUntil(() => pin.IsDigitalOn && shell.IsRecording, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(1.5));
            endsStream = true;
            var ended = Finish(waits);
            endsStream = false;
            var ofEnded = ended.Value is { } e && e.TryGetProperty("result", out var endedResult) ? endedResult : default;
            Step(1, row, "stream-ended", wasLive && State(ended) == "failed" && ofEnded.ValueKind == JsonValueKind.Object && ofEnded.GetProperty("possiblyStillOn").GetArrayLength() == 0
                && pin is { IsLevelUnknown: false, IsDigitalOn: false } && !shell.IsPreviewing, $"{Message(ended)} DIO0 is LOW, and the board confirmed it.", null);

            // Two boards: the demo board goes on, and the one that is silent still counts as connected. The recording is long enough.
            isDemo = false;
            ConnectAgain();
            Work("connect_demo_board");
            var ids = Ask("list_channels").Value?.GetProperty("channels").EnumerateArray().Select(c => c.GetProperty("id").GetString()!)
                .Where(id => id.Contains("AI0", StringComparison.Ordinal)).ToArray() ?? [];
            // No question, so the call waits for the end of the test.
            var call = link.CallAsync("run_test", JsonDocument.Parse($$"""{"name":"Two","channels":{{JsonSerializer.Serialize(ids)}},"durationSeconds":4,"limits":[{"channel":"{{ids[^1]}}","low":-50},{"channel":"{{ids[0]}}","low":-50}]}""").RootElement, CancellationToken.None);
            PumpUntil(() => shell.IsRecording && !shell.IsStartingRun && !shell.IsWaitingForFirstSample, TimeSpan.FromSeconds(20));
            PumpFor(TimeSpan.FromSeconds(1.5));
            isSilent = true;
            PumpUntil(() => call.IsCompleted, TimeSpan.FromSeconds(40));
            var two = Finish(call.Result);
            var ofTwo = two.Value is { } t && t.TryGetProperty("result", out var twoResult) ? twoResult : default;
            var kept = LoggingManager.Instance.LoggingSessions.FirstOrDefault(s => s.Name == "Two");
            Step(1, row, "one-silent-board-of-two", ids.Length == 2 && shell.ConnectedDevices.Count == 2 && State(two) == "failed" && ofTwo.ValueKind == JsonValueKind.Object
                && ofTwo.GetProperty("test").GetProperty("verdict").GetString() == "incomplete" && kept?.TestEndedEarly is { Length: > 0 },
                $"{Message(two)} The recording keeps: {kept?.TestEndedEarly}", null);

            // INV-AI-9 and INV-AI-10: a board that sends nothing from the start is not in the recording at all. Its limit could not
            // be checked, and the same input of the other board must not take its place.
            isSilent = false;
            ConnectAgain();
            Work("connect_demo_board");
            ids = Ask("list_channels").Value?.GetProperty("channels").EnumerateArray().Select(c => c.GetProperty("id").GetString()!)
                .Where(id => id.Contains("AI0", StringComparison.Ordinal)).ToArray() ?? [];
            var results = new List<string>();
            foreach (var id in ids)
            {
                isSilent = true;
                var never = Work("run_test", $$"""{"name":"Never sent","channels":{{JsonSerializer.Serialize(ids)}},"durationSeconds":4,"limits":[{"channel":"{{id}}","low":-50}]}""");
                var check = never.Value is { } n && n.TryGetProperty("result", out var ofNever) && ofNever.ValueKind == JsonValueKind.Object ? ofNever.GetProperty("test") : default;
                results.Add(check.ValueKind == JsonValueKind.Object
                    ? $"{State(never)}, {check.GetProperty("verdict")}{(check.GetProperty("limits")[0].TryGetProperty("problem", out var problem) ? $": {problem}" : "")}"
                    : $"{State(never)}: {Message(never)}");
            }

            Step(1, row, "board-never-sent", ids.Length == 2 && results.Order().SequenceEqual(["failed, incomplete", "failed, incomplete: This channel is not in the recording."]),
                string.Join(" / ", results), null);

            // The silent board has only an output, which no step switches again for a long time.
            ConnectAgain();
            Work("connect_demo_board");
            var ofOutput = shell.ConnectedDevices.First(d => d.DataChannels.Contains(pin));
            foreach (var input in ofOutput.DataChannels.Where(c => !c.IsOutput && c.IsActive).ToList()) { ofOutput.RemoveChannel(input); }
            var all = Ask("list_channels").Value?.GetProperty("channels").EnumerateArray().Select(c => c.GetProperty("id").GetString()!).ToArray() ?? [];
            var (demoInput, output) = (all.First(id => id.Contains("Demo", StringComparison.Ordinal) && id.EndsWith("AI0", StringComparison.Ordinal)),
                all.First(id => !id.Contains("Demo", StringComparison.Ordinal) && id.EndsWith("DIO0", StringComparison.Ordinal)));
            waits = Ask("run_test", $$"""{"name":"Far","channels":["{{demoInput}}"],"durationSeconds":60,"outputSteps":[{"atSeconds":0.3,"output":"{{output}}","level":"high"}],"limits":[{"channel":"{{demoInput}}","low":-50}]}""");
            PumpUntil(() => card.IsVisible, TimeSpan.FromSeconds(5));
            Click(main, card.FindControl<Button>("Yes")!);
            PumpUntil(() => pin.IsDigitalOn && shell.IsRecording, TimeSpan.FromSeconds(20));
            PumpFor(TimeSpan.FromSeconds(1.5));
            isSilent = true;
            var cut = System.Diagnostics.Stopwatch.GetTimestamp();
            PumpUntil(() => !shell.IsRecording, TimeSpan.FromSeconds(20));
            var late = System.Diagnostics.Stopwatch.GetElapsedTime(cut).TotalSeconds;
            PumpFor(TimeSpan.FromMilliseconds(200));
            var isUnknownAtOnce = pin.IsLevelUnknown;
            var far = Finish(waits);
            var ofFar = far.Value is { } f && f.TryGetProperty("result", out var farResult) ? farResult : default;
            Step(1, row, "silent-output-board", State(far) == "failed" && isUnknownAtOnce && late is > 4 and < 7 && ofFar.ValueKind == JsonValueKind.Object
                && ofFar.GetProperty("test").GetProperty("verdict").GetString() == "incomplete" && ofFar.GetProperty("possiblyStillOn").GetArrayLength() == 1 && pin.IsLevelUnknown,
                $"ended {late:0.0} s after the cut. {Message(far)} Possibly still on: {(ofFar.ValueKind == JsonValueKind.Object ? ofFar.GetProperty("possiblyStillOn").GetRawText() : "?")}", null);

            void TakeLevel(string line)
            {
                if (line.Contains("DIO:PORT:STATE 0,", StringComparison.OrdinalIgnoreCase)) { levels.Enqueue((line.EndsWith('1'), System.Diagnostics.Stopwatch.GetElapsedTime(0))); }
            }

            void ConnectAgain()
            {
                isSilent = false;
                while (shell.ConnectedDevices.Count > 0) { shell.DisconnectDeviceCommand.Execute(shell.ConnectedDevices[0]); }
                PumpUntil(() => shell.ConnectedDevices.Count == 0, TimeSpan.FromSeconds(20));
                PumpFor(TimeSpan.FromSeconds(1));
                pin = (DigitalChannel)ConnectSimulated(shell).DataChannels.First(c => c.PhysicalName == "DIO0");
                pin.IsOutput = true;
            }

            shell.Assistant.StopAssistantCommand.Execute(null);
            PumpFor(TimeSpan.FromSeconds(4));
            Step(1, row, "bar-goes", !bar.IsVisible, "the bar is gone some seconds after STOP", null);
        }
        finally
        {
            shell.Assistant.IsAllowed = false;
            StopAndDisconnect(shell);
            link.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }

        string LiveId(string end) => Ask("list_channels").Value?.GetProperty("channels").EnumerateArray()
            .Select(c => c.GetProperty("id").GetString()!).First(id => id.EndsWith(end, StringComparison.Ordinal)) ?? end;

        // Something else switches the output just after the step.
        static void SwitchBack(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DigitalChannel.IsDigitalOn) && sender is DigitalChannel { IsDigitalOn: true } output)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => output.IsDigitalOn = false);
            }
        }

        void FailAtHigh(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (sawError || e.NewItems?[0] is not string line || !line.Contains("goes to HIGH", StringComparison.Ordinal)) { return; }
            sawError = true;
            throw new InvalidOperationException("Made by HeadlessBench.");
        }

        (JsonElement? Value, string? Error) Ask(string tool, string arguments = "{}")
        {
            var call = link.CallAsync(tool, JsonDocument.Parse(arguments).RootElement, CancellationToken.None);
            PumpUntil(() => call.IsCompleted, TimeSpan.FromSeconds(40));
            return call.IsCompletedSuccessfully ? call.Result : (null, "no answer");
        }

        (JsonElement? Value, string? Error) Work(string tool, string arguments = "{}") => Finish(Ask(tool, arguments));

        (JsonElement? Value, string? Error) Finish((JsonElement? Value, string? Error) action)
        {
            for (var i = 0; i < 5 && State(action) is "running" or "waiting_for_user"; i++)
            {
                action = Ask("check_action", $$"""{"actionId":"{{action.Value?.GetProperty("actionId").GetString()}}"}""");
            }

            return action;
        }

        static string State((JsonElement? Value, string? Error) action) => action.Value?.GetProperty("state").GetString() ?? $"error: {action.Error}";

        static string Message((JsonElement? Value, string? Error) action) => action.Value?.GetProperty("message").GetString() ?? action.Error ?? string.Empty;
    }
}
