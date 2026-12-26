using System.Text;
using Android.App;
using Android.OS;
using Android.Runtime;

namespace RecordingBench;

/// <summary>Runs one command of the benchmark and gives its output to "am instrument -w".</summary>
[Instrumentation(Name = "recordingbench.Bench")]
public sealed class Bench(IntPtr handle, JniHandleOwnership transfer) : Instrumentation(handle, transfer)
{
    private string[] _args = [];

    public override void OnCreate(Bundle? arguments)
    {
        base.OnCreate(arguments);
        _args = (arguments?.GetString("args") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Start();
    }

    public override void OnStart()
    {
        base.OnStart();
        var output = new StringBuilder();
        var writer = TextWriter.Synchronized(new StringWriter(output));
        Console.SetOut(writer);
        Console.SetError(writer);
        try
        {
            Commands.Run(_args, Path.Combine(Application.Context.CacheDir!.AbsolutePath, "bench"));
        }
        catch (Exception exception)
        {
            writer.WriteLine($"FAILED: {exception}");
        }

        var results = new Bundle();
        results.PutString("stream", output.ToString());
        Finish(Result.Ok, results);
    }
}
