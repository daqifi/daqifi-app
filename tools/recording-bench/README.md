# Recording benchmark

The proof of concept for a new recording engine: [design](../../docs/recording-engine/DESIGN.md) and
[results](../../docs/recording-engine/REPORT.md). Not part of the app, of its solution or of CI.

All data is generated and goes to `RECORDING_BENCH_DIR`. One hour of today's store needs 25 GB there, and
the benchmark deletes its files at the end.

```bash
export RECORDING_BENCH_DIR=/path/to/an/empty/folder
dotnet build -c Release RecordingBench
```

| Command of `RecordingBench` | What it measures |
| --- | --- |
| `codec` | Size and speed of one chunk, next to general compressors |
| `roundtrip 1500` | Criterion 12, with damaged chunks |
| `all C typical 60 export` | Size, write, plot, export, delete of one candidate (`B1`, `B2`, `C`, `D`, `E`) and data set (`typical`, `scaled`, `wide`, `random`), for 60 minutes of recording |
| `paced C typical 20` | Criterion 4: commits at the real load, for 20 s |
| `kill C typical 100` | Criterion 11: `SIGKILL` at a random moment of a write |

Each line of output is `candidate,set,minutes,measure,value`.

- **Today's store (A)** runs through the app's own code: `RecordingBench.Today typical 60 long`. Set
  `DAQIFI_DATA_DIR` to an empty folder first, so that it cannot open real recordings.
  With `RECORDING_BENCH_COMPACT=1` it measures the compact format in the app itself.
- **On a phone:** `RecordingBench.Android` is the same code with no screen. The commands are in its project file.
- **Ahead of time**, as on iOS: `dotnet publish RecordingBench -c Release -r osx-arm64 -p:PublishAot=true`.
