using RecordingBench;

var root = Environment.GetEnvironmentVariable("RECORDING_BENCH_DIR") ?? Path.Combine(Path.GetTempPath(), "recording-bench");
return Commands.Run(args, root);
