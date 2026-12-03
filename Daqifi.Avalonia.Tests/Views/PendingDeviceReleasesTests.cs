using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The process-wide record of device closes that a reconnect must wait for (#763, review of PR
/// #764). Each test uses its own instance, not <see cref="PendingDeviceReleases.Process"/>.
/// </summary>
/// <remarks>
/// The closes here are <see cref="TaskCompletionSource"/> tasks made without
/// <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/>, so the tracker's synchronous
/// continuation runs inside <c>SetResult</c>, and each assertion after it sees the final state.
/// </remarks>
public sealed class PendingDeviceReleasesTests
{
    private const string Board = "192.168.4.1";

    [Fact]
    public void A_reconnect_waits_for_a_close_that_is_still_running()
    {
        var releases = new PendingDeviceReleases();
        var close = new TaskCompletionSource();

        releases.Add(Board, close.Task);

        Assert.False(releases.For(Board).IsCompleted);
        Assert.True(releases.For("192.168.4.2").IsCompleted);
    }

    /// <summary>
    /// The tracker lives as long as the process. A finished close must not stay as an entry, or
    /// every board address the app ever let go of stays in the dictionary.
    /// </summary>
    [Fact]
    public void A_close_that_finishes_is_removed()
    {
        var releases = new PendingDeviceReleases();
        var close = new TaskCompletionSource();
        releases.Add(Board, close.Task);

        close.SetResult();

        Assert.Equal(0, releases.Count);
        Assert.True(releases.For(Board).IsCompleted);
    }

    [Fact]
    public void A_close_that_already_finished_is_not_kept()
    {
        var releases = new PendingDeviceReleases();

        releases.Add(Board, Task.CompletedTask);

        Assert.Equal(0, releases.Count);
    }

    [Fact]
    public void A_close_that_faults_is_removed()
    {
        var releases = new PendingDeviceReleases();
        var close = new TaskCompletionSource();
        releases.Add(Board, close.Task);

        close.SetException(new IOException("socket reset"));

        Assert.Equal(0, releases.Count);
    }

    /// <summary>
    /// Two closes to one board are joined. The first close to finish must not remove the entry,
    /// because the board's slot is free only when the second close also finishes.
    /// </summary>
    [Fact]
    public void The_finish_of_an_older_close_does_not_remove_a_newer_one_for_the_same_board()
    {
        var releases = new PendingDeviceReleases();
        var older = new TaskCompletionSource();
        var newer = new TaskCompletionSource();
        releases.Add(Board, older.Task);
        releases.Add(Board, newer.Task);

        older.SetResult();

        Assert.Equal(1, releases.Count);
        Assert.False(releases.For(Board).IsCompleted);

        newer.SetResult();

        Assert.Equal(0, releases.Count);
        Assert.True(releases.For(Board).IsCompleted);
    }

    [Fact]
    public void Each_board_keeps_its_own_entry()
    {
        var releases = new PendingDeviceReleases();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        releases.Add(Board, first.Task);
        releases.Add("192.168.4.2", second.Task);

        first.SetResult();

        Assert.Equal(1, releases.Count);
        Assert.True(releases.For(Board).IsCompleted);
        Assert.False(releases.For("192.168.4.2").IsCompleted);
    }
}
