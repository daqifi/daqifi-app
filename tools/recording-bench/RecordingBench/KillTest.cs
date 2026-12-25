using System.Diagnostics;

namespace RecordingBench;

/// <summary>Criterion 11: a writer that is killed at any moment, and what the next start finds.</summary>
internal static class KillTest
{
    /// <summary>The child: commits as fast as it can, and says after each commit how many frames are safe.</summary>
    public static void Child(string id, string folder, string set)
    {
        using var store = Store.Create(id, folder);
        var generator = new Generator(set, 3518);
        var ticks = new long[352];
        var values = new double[352 * Generator.Channels];
        using var output = Console.OpenStandardOutput();
        store.Begin(7);
        for (long frames = 352; ; frames += 352)
        {
            generator.Next(ticks, values);
            store.Commit(ticks, values);
            output.Write(BitConverter.GetBytes(frames));
            output.Flush();
        }
    }

    /// <summary>With <c>dotnet RecordingBench.dll</c>, this process is <c>dotnet</c>, and it needs the path of the assembly.</summary>
    private static string[] OwnAssembly() =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? [Environment.GetCommandLineArgs()[0]] : [];

    public static void Parent(string id, string set, int kills, string root)
    {
        var random = new Random(1234);
        var delays = Enumerable.Range(0, kills).Select(_ => random.Next(1, 600)).ToArray();
        long total = 0;
        int unsaid = 0, failed = 0;
        Parallel.For(0, kills, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            var folder = Path.Combine(root, $"kill-{id}-{Environment.ProcessId}-{i}");
            try
            {
                using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [.. OwnAssembly(), "child", id, folder, set]) { RedirectStandardOutput = true })!;
                var buffer = new byte[8];
                long safe = 0;
                var reader = Task.Run(() =>
                {
                    while (child.StandardOutput.BaseStream.ReadAtLeast(buffer, 8, throwOnEndOfStream: false) == 8)
                    {
                        Volatile.Write(ref safe, BitConverter.ToInt64(buffer));
                    }
                });
                var start = Stopwatch.StartNew();
                while (Volatile.Read(ref safe) == 0 && !reader.IsCompleted && start.Elapsed < TimeSpan.FromSeconds(30)) { Thread.Sleep(1); }
                if (Volatile.Read(ref safe) == 0)
                {
                    if (!child.HasExited) { child.Kill(); }
                    child.WaitForExit();
                    throw new InvalidOperationException($"The writer did not start. It ended with code {child.ExitCode} before its first commit.");
                }

                Thread.Sleep(delays[i]);
                if (child.HasExited) { throw new InvalidOperationException($"The writer ended with code {child.ExitCode} before the kill."); }
                child.Kill();
                child.WaitForExit();
                reader.Wait();

                using var store = Store.Create(id, folder);
                var found = Measure.Verify(store, 7, set, null);
                Interlocked.Add(ref total, found);
                // One commit can be done with the child killed before it could say so.
                if (found == safe + 352) { Interlocked.Increment(ref unsaid); }
                else if (found != safe) { throw new InvalidOperationException($"{safe} frames were safe, and {found} are there."); }

                // The store must also take new recordings.
                Measure.Write(store, 8, set, 0.02, null);
                Measure.Verify(store, 8, set, null);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                Console.WriteLine($"{id} kill {i}: {ex.Message}");
            }
            finally
            {
                if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); }
            }
        });
        Console.WriteLine($"{id},{set},kills,{kills},failed,{failed},last-commit-not-reported,{unsaid},frames-checked,{total}");
        if (failed > 0) { Environment.ExitCode = 1; }
    }
}
