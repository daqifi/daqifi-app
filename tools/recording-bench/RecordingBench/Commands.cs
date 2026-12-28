using System.Globalization;

namespace RecordingBench;

/// <summary>The commands, apart from the entry point, because the phone build has its own entry point.</summary>
internal static class Commands
{
    public static int Run(string[] args, string root)
    {
        Directory.CreateDirectory(root);
        switch (args)
        {
            case ["codec"]:
                CodecBench.Run();
                return 0;
            case ["roundtrip", var rounds]:
                RoundTrip.Run(int.Parse(rounds, CultureInfo.InvariantCulture));
                return 0;
            case ["paced", var id, var set, var seconds]:
                Measure.Paced(id, set, int.Parse(seconds, CultureInfo.InvariantCulture), root);
                return 0;
            case ["export", var id, var set, var minutes]:
                Measure.ExportOnly(id, set, double.Parse(minutes, CultureInfo.InvariantCulture), root);
                return 0;
            case ["all", var id, var set, var minutes, .. var rest]:
                Measure.All(id, set, double.Parse(minutes, CultureInfo.InvariantCulture), root, rest is ["export"]);
                return 0;
            case ["kill", var id, var set, var kills]:
                KillTest.Parent(id, set, int.Parse(kills, CultureInfo.InvariantCulture), root);
                return Environment.ExitCode;
            case ["child", var id, var folder, var set]:
                KillTest.Child(id, folder, set);
                return 0;
            default:
                Console.Error.WriteLine("usage: codec | roundtrip <rounds> | paced <id> <set> <seconds> | export <id> <set> <minutes> | all <B1|B2|C|D|E> <typical|scaled|wide|random> <minutes> [export] | kill <id> <set> <times>");
                return 2;
        }
    }
}
