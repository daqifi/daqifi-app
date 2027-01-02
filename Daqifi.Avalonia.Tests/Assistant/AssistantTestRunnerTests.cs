using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Assistant;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>INV-AI-7: a step comes at its time in a test that goes on, or not at all.</summary>
public sealed class AssistantTestRunnerTests
{
    private readonly ManualClock _clock = new();
    private readonly TaskCompletionSource _begin = new();
    private readonly List<(int Step, double At)> _driven = [];
    private string _over = string.Empty;

    private Task<string> Run(params double[] steps) => AssistantTestRunner.RunAsync(steps, 5, () => _begin.Task, () => _over,
        (step, at) => { _driven.Add((step, at)); return string.Empty; }, _clock, CancellationToken.None);

    private async Task PassAsync(Task test, double seconds)
    {
        for (var i = 0; i < seconds * 20 && !test.IsCompleted; i++)
        {
            await Eventually.True(() => test.IsCompleted || _clock.LiveTimers > 0);
            _clock.Advance(TimeSpan.FromMilliseconds(50));
            _clock.FireDueTimers();
            await Task.Yield();
        }
    }

    [Fact]
    public async Task Each_step_comes_at_its_time()
    {
        _begin.SetResult();
        var test = Run(0, 2);
        await PassAsync(test, 20);
        Assert.Equal(string.Empty, await test);
        Assert.Equal([0, 1], _driven.Select(d => d.Step));
        Assert.InRange(_driven[1].At, 2, 2.5);
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(6)]
    public async Task A_step_that_is_late_does_not_come(double seconds)
    {
        var test = Run(0);
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        _begin.SetResult();
        Assert.StartsWith("The app was too slow for the step at 0 s", await test, StringComparison.Ordinal);
        Assert.Empty(_driven);
    }

    [Fact]
    public async Task No_step_comes_after_the_recording_stopped_while_the_test_began()
    {
        var test = Run(0);
        _over = "The recording stopped.";
        _begin.SetResult();
        Assert.Equal("The recording stopped.", await test);
        Assert.Empty(_driven);
    }

    [Fact]
    public async Task The_test_looks_at_its_boards_until_its_end()
    {
        _begin.SetResult();
        var test = Run(0);
        await PassAsync(test, 1);
        _over = "A board of the test is gone.";
        await PassAsync(test, 20);
        Assert.Equal("A board of the test is gone.", await test);
        Assert.Single(_driven);
    }
}
