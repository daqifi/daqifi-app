using Daqifi.Desktop.Common;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// This assembly's entry point, in place of the empty one that the test SDK generates
/// (<c>GenerateProgramFile</c> is off in the csproj). <c>dotnet test</c> never calls it. A test
/// that needs a new process, because a type keeps its state for the life of the process (as
/// <see cref="AppDataPaths"/> does), starts this assembly again with <c>dotnet exec</c> and a
/// probe name. See <see cref="ChildProcess"/>.
/// </summary>
internal static class ChildProcessEntry
{
    public static int Main(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            // The start of the Windows app (#1165): the install root is the parent of the folder
            // the child starts in, as {root}\current is for the installed app.
            case ChildProcess.LeaveInstallFolder:
                var started = Environment.CurrentDirectory;
                ExternalLaunch.LeaveInstallFolder(Path.GetDirectoryName(started));
                Console.WriteLine(started);
                Console.WriteLine(Environment.CurrentDirectory);
                Console.WriteLine(AppDataPaths.DataDirectory);
                Console.WriteLine(AppDataPaths.DataDirectoryFault is null ? "no fault" : "fault");
                Console.WriteLine(AppDataPaths.TestExportPath ?? "no export path");
                return 0;

            case ChildProcess.RecordInChunks:
                Loggers.ChunkedRecordingWriteTests.RecordWithoutEnd(args[1]);
                return 0;

            case ChildProcess.ConvertRecording:
                Loggers.RecordingConverterTests.ConvertInAProcessOfItsOwn(args[1], int.Parse(args[2]));
                return 0;

            default:
                return 2;
        }
    }
}
