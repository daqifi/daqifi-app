namespace Daqifi.SignalLab;

/// <summary>Whether the recording passes a test of the user.</summary>
public sealed partial class RecordedLabViewModel
{
    private (IRecording Recording, RecordedTest Result)? _foundTest;

    /// <summary>
    /// Checks the whole recording, wherever the plot and the cursors are: a pass of the part that happens to show would
    /// look like a pass of the recording.
    /// </summary>
    private void RunTest(IRecording recording)
    {
        Range = RangeHint = Warning = string.Empty;
        Test.Load();
        if (Test.Selected is not { Limits.Count: > 0 } test)
        {
            Test.ShowNothing(string.Empty);
            return;
        }

        if (_foundTest is { } found && found.Recording == recording && ReferenceEquals(found.Result.Test, test))
        {
            Test.Show(recording, found.Result, _origin);
            return;
        }

        (SignalKey, string)[] signals = [.. Signals.Select(s => (s.Identity, s.Unit))];
        Run(isFast: false, token =>
        {
            if (RecordedTest.Run(recording, signals, test, token) is not { } result) { return ShowGone; }
            return () =>
            {
                _foundTest = (recording, result);
                Test.Show(recording, result, _origin);
            };
        });
    }

    /// <summary>Shows on the plot where a channel was past its limit for the first time.</summary>
    private void MarkFailure(Analysis.LimitEvent first)
    {
        MarkerAt = PlaceOf(first.FromTicks);
        MarkerTo = PlaceOf(first.ToTicks);
    }
}
