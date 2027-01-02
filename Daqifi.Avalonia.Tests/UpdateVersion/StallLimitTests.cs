using Daqifi.Desktop.UpdateVersion;
using Xunit;

namespace Daqifi.Avalonia.Tests.UpdateVersion;

public class StallLimitTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task A_download_that_receives_nothing_more_ends_and_says_so()
    {
        using var file = new MemoryStream();

        var error = await Assert.ThrowsAsync<TimeoutException>(() => StallLimit.RunAsync(file, TimeSpan.FromMilliseconds(50),
            async (stream, token) =>
            {
                await stream.WriteAsync(new byte[] { 1, 2, 3 }, token);
                await Task.Delay(Timeout.Infinite, token);
            }).WaitAsync(Long));

        Assert.Contains("nothing arrived", error.Message);
        Assert.Equal([1, 2, 3], file.ToArray());
    }

    [Fact]
    public async Task A_slow_download_takes_longer_than_the_limit_and_finishes()
    {
        // Ten parts, 0.3 s apart: 3 s in all, with a limit of 2 s for each.
        using var file = new MemoryStream();

        await StallLimit.RunAsync(file, TimeSpan.FromSeconds(2), async (stream, token) =>
        {
            for (byte part = 0; part < 10; part++)
            {
                await Task.Delay(300, token);
                await stream.WriteAsync(new[] { part }, 0, 1, token);
            }
        }).WaitAsync(Long);

        Assert.Equal(10, file.Length);
    }

    [Fact]
    public async Task Cancel_stays_a_cancel()
    {
        using var cancel = new CancellationTokenSource();

        var download = StallLimit.RunAsync(Stream.Null, Long, (_, token) => Task.Delay(Timeout.Infinite, token), cancel.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(Long));
    }

    [Fact]
    public async Task Another_error_passes_through()
    {
        await Assert.ThrowsAsync<IOException>(() => StallLimit.RunAsync(Stream.Null, Long,
            (_, _) => throw new IOException("disk full")));
    }
}
