using Daqifi.Desktop.Exporter;
using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// Pins <see cref="OptimizedLoggingSessionExporter.PublishWithoutReplacing"/>: the export's final
/// step when the user did not agree to replace a file at the destination.
///
/// <para>
/// It used to be <c>File.Move(staging, destination, overwrite: false)</c>. On macOS and Linux .NET
/// checks that the destination is absent and only then renames, and a rename replaces, so two
/// exports finishing together on one free name could both "succeed" with the second replacing the
/// first (review of PR #722). The race test below makes that happen many times over; it asserts the
/// outcome of every round, not a timing, so with the fix it cannot fail on a slow machine.
/// </para>
/// </summary>
public sealed class NoReplacePublishTests : IDisposable
{
    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "daqifi-publish-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    private string Staged(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void A_free_name_gets_the_staged_file()
    {
        var staging = Staged("staging-a", "new export");
        var destination = Path.Combine(_root, "run.csv");

        OptimizedLoggingSessionExporter.PublishWithoutReplacing(staging, destination);

        Assert.Equal("new export", File.ReadAllText(destination));
        Assert.False(File.Exists(staging));
    }

    [Fact]
    public void A_taken_name_is_refused_and_left_as_it_was()
    {
        var staging = Staged("staging-a", "new export");
        var destination = Staged("run.csv", "the user's file");

        Assert.ThrowsAny<IOException>(() => OptimizedLoggingSessionExporter.PublishWithoutReplacing(staging, destination));

        Assert.Equal("the user's file", File.ReadAllText(destination));
        // The staging file is the caller's to discard; RunExport does.
        Assert.True(File.Exists(staging));
    }

    /// <summary>
    /// Two publishers start together on the same free name, 300 times. In every round exactly one
    /// must win, and the file must hold the winner's content: a round where both report success is
    /// a round where one export silently replaced the other.
    /// </summary>
    [Fact]
    public async Task Two_exports_finishing_together_on_one_name_never_both_win()
    {
        const int Rounds = 300;
        var bothWon = 0;
        var neitherWon = 0;
        var wrongContent = 0;

        for (var round = 0; round < Rounds; round++)
        {
            var destination = Path.Combine(_root, $"run-{round}.csv");
            var stagings = new[] { Staged($"a-{round}", "A"), Staged($"b-{round}", "B") };
            var won = new bool[2];
            using var start = new Barrier(2);

            // Two dedicated threads, so the barrier never waits on a busy thread pool.
            var publishers = Enumerable.Range(0, 2).Select(i => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                try
                {
                    OptimizedLoggingSessionExporter.PublishWithoutReplacing(stagings[i], destination);
                    won[i] = true;
                }
                catch (IOException)
                {
                    // Lost the name: the correct outcome for one of the two.
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            await Task.WhenAll(publishers);

            if (won[0] && won[1]) { bothWon++; }
            else if (!won[0] && !won[1]) { neitherWon++; }
            else if (won[0] != won[1] && File.ReadAllText(destination) != (won[0] ? "A" : "B")) { wrongContent++; }
        }

        Assert.True(bothWon == 0 && neitherWon == 0 && wrongContent == 0,
            $"of {Rounds} rounds, {bothWon} had both exports report success (one replaced the other), " +
            $"{neitherWon} had neither succeed, and {wrongContent} left the loser's content in place");
    }
}
