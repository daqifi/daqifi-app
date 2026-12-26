# Recording engine: benchmark report

Measured on 2026-12-23. The candidates, the test data and the 13 pass criteria are in
[`DESIGN.md`](DESIGN.md), which was written before any of this code. The code is in
[`tools/recording-bench`](../../tools/recording-bench/README.md).

## Result

**The gate is passed. The recommendation is candidate C: compressed chunks in the app's own SQLite
database.** One hour of 16 channels at 3,518 Hz (202.6 million samples) needs 175 MB and not 18 GB.

| | Today (A) | C | Change |
| --- | --- | --- | --- |
| Size of one hour | 18.1 GB (89.1 B/sample) | 175 MB (0.862 B/sample) | 103 times smaller |
| Plot, exact picture of one hour | 107 s | 0.18 s | 600 times faster |
| Plot, first picture of one hour | 1.8 s | 0.2–0.7 s from the disk, then 0.01–0.17 s | see "The criteria" |
| Export of one hour, first percent | 83 s (busy computer) | 0.87 s | |
| Space that a delete gives back | none | 99.8 % in 0.4 s | see "Costs", point 1 |

C, D and E use the same chunks, and all three pass. As `DESIGN.md` says, the choice between them is the
lowest cost in complexity and in risk to data, and not the smallest file. C wins: it has one file,
SQLite does all of the crash safety, and the backup, the repair and DELETE ALL of the app work as they
do now.

## The criteria

"One hour" is the `typical` set. D has export numbers only from a busy computer (see "Limits").

| # | Criterion | A | B1 | B2 | **C** | D | E |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `typical` ≤ 4 B/sample | 89.1 ✗ | 52.1 ✗ | 29.6 ✗ | **0.862 ✓** | 0.848 ✓ | 0.862 ✓ |
| 2 | `random` ≤ 10 B/sample | – | 52.1 ✗ | 30.7 ✗ | **8.07 ✓** | 8.03 ✓ | 8.08 ✓ |
| 3 | Write ≥ 10 x the load | 10.8 ✓ | 18.3 ✓ | 9.9–19.7 | **232 ✓** | 17.3 ✓ | 222 ✓ |
| 4 | Longest commit at 1 x load ≤ 500 ms | – | 13 ✓ | 16 ✓ | **14 ✓** | 26 ✓ | 23 ✓ |
| 5 | First picture of one hour ≤ 1 s | 1.77 ✗ | – | – | **0.2–0.7 ✓** | 0.27 ✓ | 0.53 ✓ |
| 6 | Exact picture of one hour ≤ 5 s | 107 ✗ | – | – | **0.18 ✓** | 0.22 ✓ | 0.25 ✓ |
| 7 | Export of one hour not slower than A | 372 s | – | – | **34–38 s ✓** | ✓ | ✓ |
| 8 | First percent and Cancel ≤ 1 s each | 83; 8.7 ✗ | – | – | **0.87; 0.04 ✓** | (1.1; 0.07) | (4.7; 0.15) |
| 9 | Delete ≤ 1 s | 0.03 ✓ | 0.0003 ✓ | 0.0005 ✓ | **0.013 ✓** | 0.012 ✓ | 0.16 ✓ |
| 10 | ≥ 95 % of the space back in 10 s | 0 % ✗ | – | – | **99.8 %, 0.4 s ✓** | 100 % ✓ | 100 % ✓ |
| 11 | 100 `SIGKILL`s | – | ✓ | – | **✓** | ✓ | ✓ |
| 12 | Round trip, bit for bit | – | – | – | **✓** | ✓ | ✓ |
| 13 | Phones | ✓ | ✓ | ✓ | **✓** | ✓ | ✓ |

"–" means not measured at that size: B1 and B2 fail criterion 1, so they got no one-hour run. B1 and B2
were measured at 30 s. Rows of any kind cost at least 30 bytes for each sample, so normalized tables alone cannot
solve #994.

Four results need an explanation:

- **Criterion 5 passes, but a busy disk can break it.** The first version of this report said 0.006 s. That was wrong:
  the benchmark read one of the 16 channels. It now makes the four points of each channel for each
  chunk (191,936 points), and compares the lowest and the highest of each channel with the exact picture. In
  six of eight runs of C, the first read took 0.18 to 0.7 s, because the summaries are at 3,092 places
  of the file. In the other two it took 6.3 and 7.3 s, while other work used the same disk (load averages 24 and 31).
  A second read takes 0.01 to 0.17 s, except one of 4.8 s in the same busy run. The summaries in a table of their own were not faster.
- **Criterion 8 has a thin margin.** Core reports progress in whole percents, and 1 % of one hour is 2
  million samples. C needed 0.87 s for them on a computer with some other work, and 4.4 s when four
  exports and a build ran at the same time. A longer recording, or a phone, needs longer than 1 s for its first
  percent. The file grows from the first moment, and Cancel always works at once, which is the main part of #1248.
- **The export time of A is from a busier computer** (load average 14 to 27) than that of C (10). At
  5 minutes, one after the other at the same load, A needed 12.5 s and C needed 3.0 s.
- **Criterion 11 tests a crash of the app, not a loss of power.** All candidates in SQLite have the same
  journal and the same settings as the app has now, so for them a loss of power is as safe as it is today. D would need
  its own test for that.

### Crash test

A child process writes the paced load and prints the number of each finished commit. The parent kills
it with `SIGKILL` at a random moment, opens the store, and compares each stored frame, bit for bit, with
the generator. 100 kills for each candidate:

| | Failed | Frames checked |
| --- | --- | --- |
| B1 | 0 | 982,432 |
| C | 0 | 1,949,728 |
| D | 0 | 536,800 |
| E | 0 | 2,502,016 |

### Round trip

1,500 random recordings (15,736,507 rows) came back exactly. They have infinities, -0.0, subnormals, all kinds
of NaN, repeated times, clocks that go back or overflow, and channels that miss samples or change their
order. 30,000 chunks with one changed bit or a cut end were all refused. All candidates gave the same
picture (one hash of each lowest and highest value and its time) and a CSV of the same length as that
of the app today.

## What makes it small

Bytes for each sample in one chunk of 4,096 frames:

| Set | Our codec | + Deflate | + Brotli 1 | + Brotli 4 | XOR, shuffle, Deflate | Integer ADC counts, Deflate |
| --- | --- | --- | --- | --- | --- | --- |
| `typical` | **0.84** | 0.71 | 0.64 | 0.61 | 5.53 | 0.84 |
| `scaled` | **1.22** | 1.22 | 1.13 | 1.06 | 5.55 | 0.84 |
| `wide` | **1.66** | 1.37 | 1.24 | 1.12 | 6.03 | 1.10 |
| `random` | **8.01** | 8.38 | 7.93 | 7.93 | 8.34 | – |

- **Times cost almost nothing.** A recording has one step, so a chunk stores that step and the frames
  where the time is different.
- **Doubles need no calibration data.** The task asked if the integer ADC counts would pack better. The
  answer is no for a usual device, and only a little for an 18-bit ADC. A chunk stores the few different doubles
  of each channel as a sorted table, and then the place of each sample in it. This is the count again, but it
  is found from the values. So Core does not have to pass the counts, and a stored value is the exact
  double of today.
- **A general compressor is not worth it.** It saves 0.1 to 0.5 bytes and makes the read slower. A general
  method that knows nothing of the values (XOR, shuffle, Deflate) is six times worse.

The codec writes 11 to 49 million samples each second and reads 180 to 720 million, on one core. The
write includes a decode that checks each bit before the commit.

## On a phone

A Galaxy A16 (Android 16), a Release build with the build settings of the app's Android project, no screen:

| | C, 10 min | C, one hour | B1, 1 min |
| --- | --- | --- | --- |
| Bytes for each sample | 0.862 | 0.862 | 52.5 |
| Write | 28 x the load | 29 x | 5.6 x |
| Longest commit | 27 ms | 55 ms | 35 ms |
| First picture | 8–15 ms | 41–57 ms | 0.33 s |
| Exact picture | 0.40 s | 2.4 s | 3.0 s |
| Export | 68 s | – | – |
| Delete, and all space back | 0.24 s | 2.3 s | 12.7 s |

At the real load, C used 17 % of one core of the phone, and its longest commit was 40 ms. On the Mac it used
1.5 %, and B1 6.2 %.

iOS: the same code published ahead of time (`PublishAot`) with no warning about trimming or dynamic code. That
binary passed 300 rounds of the round trip and 10 kills each for C, D and E on the Mac. It was not run on
an iPhone. It needs no native library that the app does not have.

## Costs of C

1. **Space after a delete needs a database that can shrink.** SQLite gives pages back only from a database
   with `auto_vacuum`. A new database can have it from the start. An existing one needs one `VACUUM`, which
   writes the complete file again. The benchmark used a new database. For existing ones, #1042 has the
   way: a small database at the start, a large one after a delete. Without that, chunks still use 100 times fewer pages,
   and the pages of deleted recordings are used again by the next one.
2. **An older version of the app does not know the chunks.** It deletes the session row of a recording
   with no row in `Samples` at its start, and version 4.0.2 then shows an empty list when the row does not go. So
   each compact recording keeps one row there, the marker. The older version lists the recording, and
   its plot says "Update DAQiFi to see this recording". A trigger keeps the recording when the user deletes it there.
3. **A format that is ours.** SQL can no longer read a sample. We must read version 1 for as long as
   users have such files. Tests must pin its bytes.
4. **Damage costs more.** A damaged page now costs up to 1.2 s of all channels, and not some samples. Each
   chunk has a checksum, so the damage is found and never read as other values.
5. **Two formats in the readers.** Existing recordings stay as they are, so the app must read both, and each reader
   needs a test that compares them.

Why not D or E: D is the smallest by 2 %, but we would have to write and prove our own crash recovery, and
each commit waits for its own flush. Both D and E put each recording in a file of its own next to the row
that names it. The two can then disagree (a file with no row, a row with no file), a user who copies
the database copies no samples, and DELETE ALL, the backup and the repair would all need new code. E also
failed at first with `database is locked`, when many readers opened and closed one file.

## Limits of these measurements

- The Mac (M3 Pro, 12 cores) had work from other sessions. Load averages: 8 to 13 for C and D, 11 to 16 for
  E, 14 to 27 for A. A second run of C for one hour gave 0.15 s for the exact picture (0.18 s before) and 0.27 s for the space (0.40 s before). The differences between A and C are 10 to 600 times, which is far more than
  this spread. The differences between C, D and E are not, so the choice between them does not use speed.
- The one-hour exports of D and E ran at the same time as others: D 50 s, E 165 s, and C in that
  run 165 s. At 5 minutes, one at a time, all three needed 3.1 to 4.2 s. So these numbers show the load, and not a
  difference between the candidates.
- The one-hour pictures of A were measured once (exact) and three times (first).
- The samples are generated. They pass through Core's own time and scaling code, but no real board was used.

## Next

Phase 2, as small pull requests, behind a setting that is off: the format and its tests, the readers, the write
path, and a conversion of old recordings that is tested but that nothing starts.
