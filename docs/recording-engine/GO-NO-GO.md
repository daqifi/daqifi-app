# Compact format: go or no-go

24 December 2026. The format is **off**, and this page changes nothing. It is the evidence for the decision
to turn it on for new recordings, and later for old ones.

## Answer

**Go for a beta, not yet for everyone.** Nothing in the evidence is against the format. But all of it is from one
Mac, with generated data. Before it is on for each user, it needs the three things under "Before it is on for everyone".

**No-go for the conversion of old recordings, for now.** It passed the same tests after two reviews, but it is the only part that
removes data that a user has today. Turn it on one release after the format, and only when the user asks for it.

## Evidence

| Question | Test | Result |
| --- | --- | --- |
| Does a crash lose samples? | `SIGKILL` at a random moment of a recording (rows, compact), a conversion, and a delete (rows, compact): 170 each, 850 in all. In 800 the work had not ended | 0 failures. Each commit that the recording had reported was there, and each sample had its value. The next recording worked |
| And a loss of power? | In 280 of the 850, the end of the journal was also cut | 0 failures. The last commits of a recording can be gone. What is left is correct, with no hole, and no other recording changed |
| Does the app work with it? | The nine scripted app states of CI that store a recording, with the format on and all open storage PRs together: lose the device while it records, open, rename, search, delete, import, and an export that fails | All pass |
| Do both formats give the same? | 500 random recordings (34 million samples): one to three devices, gaps, clocks that go back, channels that start late, infinite and very small values. Rows, compact and converted, through the list, the plot, the zoom, the range reader and four kinds of export | 37,000 comparisons, 0 differences other than the ones below |
| Does it hold for a long recording? | 16 channels at 3,518 Hz with readers at the same time, then a check of each sample: 90 minutes at the real speed, and 8 hours of samples as fast as possible | 304 million and 1.62 billion samples, all correct. 0.87 and 0.88 bytes for each sample. The program used 113 MB at most at the real speed, and 416 MB in the fast one |
| Is it small and fast? | [REPORT.md](REPORT.md): 16 channels at 3.5 kHz | 0.862 bytes for each sample, and 89.1 in the app of today. One hour is 175 MB, and not 18.1 GB |
| What does an older version do? | The storage code of 4.0.2 on a database with compact recordings: list, open, export, delete, record | It lists them and shows "Update DAQiFi to see this recording". No sample was lost, also after a delete there |
| Does an export start and stop fast? (#1248) | 57 million samples. The time to more than 0 %, and to the end after a cancel at four moments | Compact: 0.1 s, cancel in 40 ms or less. Rows: 1.4 s, cancel in 86 ms or less. Rows from a version that stored no channel list: 17 s (the app says "Preparing"), cancel in 2 ms or less |

A cut journal is what a loss of power can leave: the last writes are not on the disk. Both formats lose the
last commits then. This was made on a file, and not with a computer that lost its power.

## What the tests found, and what was corrected

1. Version 4.0.2 could not load its list when one compact recording was there. Each compact recording now leaves one marker row for it.
2. Two devices came in another order in the plot, and a value of -0 was "-0" in a CSV of one format only.
3. A converted copy of a recording from the old Windows data folder would be offered for import again. Such recordings are not converted.
4. A copy that a crash left damaged stopped the conversion. It now starts again.
5. An interrupted conversion could be offered for import as a recording with a part of its samples (found in review). It is now left out.
6. An independent review found that an export during a conversion could give a file with channels missing. The recording was complete. Each read now has one view of the database from its first question to its last sample.
7. The same review: the last step of a conversion held up the start of a recording for some seconds, for the first two recordings of a user. An older version could delete the names of the devices.

## Known differences

- When a channel of one device starts late, the legend can show the same channel of two devices in the other order.
- When the color of a channel changes in a recording, and the channel starts late or a clock goes back, the line can have the other color of the two.
- The first, quick picture of a long recording takes other points. The exact picture that replaces it is the same.
- An older version cannot delete a compact recording: it comes back in its list.

## Before it is on for everyone

1. **A phone.** The benchmark ran on a Galaxy A16, but the app with this format did not. Record, close the app by force, and open the recording.
2. **Windows.** Nothing of this ran there. CI runs the unit tests on Linux, and builds the macOS, iOS and Android apps.
3. **A real board, one hour,** and a computer that loses power while it records.

## The switch

- `CompactRecordings` in `DAQifiConfiguration.xml`: new recordings and imports. A recording stays in the format of its first commit, so on and off again is safe at each moment. Off does not change a compact recording back: this version reads both.
- `ConvertOldRecordings` in the same file: works only together with the first.
- To go back: turn both off. A version that does not have the readers shows only the marker.

## Run it again

The programs are in `tools/recording-bench` (`kills`, `compare`, `soak`, `export-start`, and `OlderBuild`). See its README.
