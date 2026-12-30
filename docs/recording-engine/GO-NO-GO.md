# Compact format: go or no-go

24 December 2026. The evidence for the decision to turn the format on for new recordings, and later for old ones.

**Decided on 29 December 2026 by the maintainer:** on in the next beta. So new recordings and imports are compact
in each beta, and stay rows in each stable release until the maintainer decides, with the checks under "Before it is on for everyone".
Old recordings are not converted.

## Answer

**Go for a beta, not yet for everyone.** Nothing in the evidence is against the format. But all of the
evidence below is from one Mac, with generated data. What came after it is under "Before it is on for everyone".

**No-go for the conversion of old recordings, for now.** It passed the same tests after two reviews, but it is the only part that
removes data that a user has today. Turn it on one release after the format, and only when the user asks for it.

## Evidence

| Question | Test | Result |
| --- | --- | --- |
| Does a crash lose samples? | `SIGKILL` at a random moment of a recording (rows, compact), a conversion, and a delete (rows, compact): 170 each, 850 in all. In 800 the work had not ended | 0 failures. Each commit that the recording had reported was there, and each sample had its value. The next recording worked |
| And a loss of power? | In 280 of the 850, the end of the journal was also cut | 0 failures. The last commits of a recording can be gone. What is left is correct, with no hole, and no other recording changed |
| And a full disk? | The same five kinds of work on a small disk image that gets full at a random moment, with a `SIGKILL` while it is full: 500 in all. In 235 the work could not go on | 0 failures. No reported commit was lost, no recording had a hole, and the work was completed when there was space again. With almost no space left, SQLite cannot open the database at all, in both formats |
| And a damaged file? | 3,000 databases, each with one damaged place: a bit, a byte, a page of zeros, a page in the wrong place, or a short file. In 1,500 of them it was in the tables and indexes that tell where the samples are | Compact: 27,018 reads, 0 with wrong samples. Each one was correct or an error, but 4 exports had a wrong name or type of a channel, which has no checksum. Rows, for comparison: 498 of 4,503 reads gave wrong samples with no error |
| Does the app work with it? | The nine scripted app states of CI that store a recording, with the format on and all open storage PRs together: lose the device while it records, open, rename, search, delete, import, and an export that fails | All pass |
| Do both formats give the same? | 500 random recordings (34 million samples): one to three devices, gaps, clocks that go back, channels that start late, infinite and very small values. Rows, compact and converted, through the list, the plot, the zoom, the range reader and four kinds of export | 37,000 comparisons, 0 differences other than the ones below |
| Does it hold for a long recording? | 16 channels at 3,518 Hz with readers at the same time, then a check of each sample: 90 minutes at the real speed, and 8 hours of samples as fast as possible | 304 million and 1.62 billion samples, all correct. 0.87 and 0.88 bytes for each sample. The program used 113 MB at most at the real speed, and 416 MB in the fast one |
| Is it small and fast? | [REPORT.md](REPORT.md): 16 channels at 3.5 kHz | 0.862 bytes for each sample, and 89.1 in the app of today. One hour is 175 MB, and not 18.1 GB |
| What does an older version do? | The storage code of 4.0.2 on a database with compact recordings: list, open, export, delete, record | It lists them and shows "Update DAQiFi to see this recording". No compact recording lost a sample, also after a delete there. It also deleted a recording whose conversion had stopped in the middle, and used its number for a new one. The conversion then went on correctly |
| Does an export start and stop fast? (#1248) | 57 million samples. The time to more than 0 %, and to the end after a cancel at four moments | Compact: 0.1 s, cancel in 23 ms or less. Rows: 0.8 s, cancel in 6 ms or less. Rows from a version that stored no channel list: 14 s (the app says "Preparing"), cancel in 2 ms or less |

A cut journal is what a loss of power can leave: the last writes are not on the disk. Both formats lose the
last commits then. This was made on a file. The test with a
computer that is switched off is number 4 under "Before it is on for everyone".

On 29 December 2026, with the version `4.2.0-beta.1`, so with the format on: 18 scripted app states, among them markers,
the demo board and timed recordings, had the same results as with rows. The tests of an interrupted import and of a save
that is tried again run with both formats. The other tests that read the table `Samples` themselves store rows, whatever
the version is.

## What the tests found, and what was corrected

1. Version 4.0.2 could not load its list when one compact recording was there. Each compact recording now leaves one marker row for it.
2. Two devices came in another order in the plot, and a value of -0 was "-0" in a CSV of one format only.
3. A converted copy of a recording from the old Windows data folder would be offered for import again. Such recordings are not converted.
4. A copy that a crash left damaged stopped the conversion. It now starts again.
5. An interrupted conversion could be offered for import as a recording with a part of its samples (found in review). It is now left out.
6. An independent review found that an export during a conversion could give a file with channels missing. The recording was complete. Each read now has one view of the database from its first question to its last sample.
7. The same review: the last step of a conversion held up the start of a recording for some seconds, for the first two recordings of a user. An older version could delete the names of the devices.
8. A damaged index could hide a part of a compact recording, or all of it, and the app showed a shorter one with no error. It now compares the number of samples with the stored count, and gives an error.
9. The conversion also ran in a damaged database, and in 2 of 1,500 tests a recording could not be read after it. It now asks SQLite for damage first, and then converts nothing.
10. A review found one more case of number 8. After a conversion, the old rows go in batches. When the list of the channels was damaged before the last batch, the app took the rows that were left for the whole recording. Also, the start of the app deleted a recording without its list of channels as an empty one. Now it stays in the list, and each read gives an error.

## Known differences

- When a channel of one device starts late, the legend can show the same channel of two devices in the other order.
- When the color of a channel changes in a recording, and the channel starts late or a clock goes back, the line can have the other color of the two.
- The first, quick picture of a long recording takes other points. The exact picture that replaces it is the same.
- An older version cannot delete a compact recording: it comes back in its list.

## Before it is on for everyone

1. **A phone: done** on 29 December 2026. Galaxy A16, Android 16, Release build of 4.2.0-beta.1 (`5d87b7d6`), demo board.
   The app was closed by force while it recorded, and the recording opened again.
2. **Windows: done** on 29 December 2026. The published 4.2.0-beta.1 on Windows 11 ARM64 (x64 app through emulation), demo
   board. The app was ended by force while it recorded. 0.2 seconds were missing at the end, and the recording could be
   opened, exported and deleted. 4.1.1 opened and exported it too.
3. **A real board, one hour: done** on 29 December 2026. Nyquist 1, firmware 3.10.0, USB, 16 inputs at 3,500 Hz, on macOS:
   201,609,696 samples in 3,600.2 seconds, no gaps. It opened in 0.3 seconds, and the CSV had every row.
4. **A computer that loses power while it records: done** on 30 December 2026, two times. A Windows 11 virtual machine was
   switched off hard while main (`8a495d41`, built as 4.2.0-beta.2) recorded the demo board, 16 inputs at 100 Hz. At most
   0.7 seconds were missing at the end, with no holes. SQLite found no damage, and the app listed both recordings without
   an error. The virtual disk is not a real one: its host kept its power.

## The switch

- `CompactRecordings` in `DAQifiConfiguration.xml`, `true` or `false`: new recordings and imports. Without it, the version
  decides: on in a beta (a version with a `-`), off in a stable release. A recording stays in the format of its first
  commit, so on and off again is safe at each moment. Off does not change a compact recording back: this version reads
  both, and so do 4.1.0 and 4.1.1.
- `ConvertOldRecordings` in the same file: works only with `true` for both in the file. The default of a beta does not count.
- To go back: write `false` in both. A version that does not have the readers shows only the marker.

## Run it again

The programs are in `tools/recording-bench` (`kills`, `full-disk`, `damage`, `compare`, `soak`, `export-start`, and `OlderBuild`). See its README.
