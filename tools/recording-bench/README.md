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
- **The evidence for [GO-NO-GO](../../docs/recording-engine/GO-NO-GO.md)** is in `RecordingBench.Today/Proof.cs`. It needs both
  folders too, and each command gives an exit code of 1 after a failure:
  - `kills 150 77`: ends the process 150 times in each of five kinds of work, with the random seed 77.
  - `full-disk <folder> 40 9`: the same on a disk that gets full. The folder must be on a disk image of 1 GB or less, because it fills it:
    `hdiutil create -size 160m -fs APFS -volname full full.dmg`, then `hdiutil attach -mountpoint <folder> full.dmg`.
    It makes a folder of its own there for each run, and deletes only that one. After a run that was ended early, delete the folder `full-disk-…`.
  - `damage 1500 4`, `damage 1500 3 places`: one damaged place in a database, 1500 times. `places` damages only the tables and indexes that tell where the samples are.
  - `compare 400 2`: 400 random recordings in both formats, through each reader and export.
  - `soak 480`, `soak 90 realtime`: a recording of that many minutes with readers at the same time, then a check of each sample.
  - `export-start 17`: the time to the first progress of an export, and to its end after a cancel (#1248). It needs 6 GB.
  - `make <folder>`, then `OlderBuild` with the code of an older version, which works in a copy, then `check <copy> after`. The commands are in its project file.
- **On a phone:** `RecordingBench.Android` is the same code with no screen. The commands are in its project file.
- **Ahead of time**, as on iOS: `dotnet publish RecordingBench -c Release -r osx-arm64 -p:PublishAot=true`.
