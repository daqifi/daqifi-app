# Recording engine: design and pass criteria

Status: written on 2026-12-23, before any benchmark code. The pass criteria below do not change after
the first measurement. The results go in `REPORT.md`, next to this file.

Issues: #994 (size), #1248 (export start and Cancel), #1039 (space after a delete), #662 (gaps),
#1209 (an import that replaces an incomplete import).

## 1. What the app does today

One sample is one row of `Samples`: session ID, value (REAL), time (INTEGER), type, device name,
channel name, serial and colour. One index covers `(LoggingSessionID, TimestampTicks)`.

| Path | Code | Behaviour |
| --- | --- | --- |
| Write | `SessionSampleWriter`, `SampleInsert` | A queue. Every 100 ms, one transaction inserts what waits. A failed batch is kept and tried again. |
| First picture | `SessionDataRepository.LoadInitialSession`, `LoadSampledData` | The first 100,000 rows, then 3,000 index seeks. |
| Exact picture, zoom | `LoadEnvelope`, `ReadEnvelope` | Reads every row of the range and keeps the lowest and highest of each part, the mean of each part, and the gaps. |
| Export | `LoggingSessionSampleSource`, Core `CsvExporter` | Channels from the metadata and the first rows, then every row in time order. |
| List | `LoggingManager` | A session is listed when it has a row in `Samples`. Duration is MIN and MAX of the time. |
| Import | `SdCardSampleWriter`, `ImportedSessionStore` | The same rows, 1 transaction for each batch. The status goes from `Importing` to `Complete`. |
| Delete | `DeleteSession`, `DeletedSamplePurge` | The session row goes at once. The samples go in batches of 50,000. The file does not get smaller. |
| Migration | `DatabaseMigrator` | A pending migration first copies the whole database file as a backup. |

Since #994 was written, new recordings store an empty device name, so a row is smaller than the 98
bytes in the issue. The benchmark measures the present row, not the one in the issue.

Three facts limit a new design:

1. **An older build can open the same database.** At start it deletes each `Sessions` row that has no
   row in `Samples` (`RemoveAbandonedEmptySessions`). It would do that to every recording that is
   stored in another way. A new format must protect its session rows against that.
2. **A migration costs a full copy of the database.** Users have databases of many GB. A format that
   is OFF must not change the database of a user who did not turn it on.
3. **A stored value is a `double`, and it must come back bit for bit.** The app does not keep the ADC
   count. The value is `count / resolution * range * calM * internalM + calB`, and then possibly a
   user expression.

## 2. Candidates

| ID | Name | Shape |
| --- | --- | --- |
| A | Today | `Samples`, as above. Through the app's own code. |
| B1 | Normalized rows | `(ID, StreamChannelId, Ticks, Value)` and an index. The recommendation of #994. |
| B2 | Clustered rows | B1 with no row ID: the primary key is `(SessionId, Ticks, Channel, Seq)`, `WITHOUT ROWID`. |
| C | Chunks in the database | One row holds up to 4,096 frames of one device, by column, compressed. |
| D | One chunk file for each recording | The same chunks, in a file format of our own, with a CRC for each chunk. |
| E | One SQLite file for each recording | The same chunks as C, in a small database for each recording. |

### The chunk

C, D and E use one codec. A chunk holds the rows of one device in their insert order:

- **Time**: the first tick, the usual step, and the frames where the step is different.
- **Values**, for each channel, the smallest of: one constant; a table of the distinct values and the
  packed index of each sample; the raw 8 bytes. An ADC gives few distinct values, so the table is
  small, and it needs no knowledge of the calibration. The table itself stores each value as a step on
  a grid plus a correction in units of the last place, so it stays exact.
- **Summary**, for each channel: lowest, highest, sum, count. A zoomed-out plot needs only this.
- An optional general compressor (Deflate or Brotli) on top, only if the measurement supports it.

The writer decodes each chunk and compares it bit for bit before it commits it. If a channel does not
come back exactly, the writer stores that channel raw. So a defect in the packer costs space, not data.

### The tail

A large chunk compresses well, but a crash must not lose the samples that wait for it. So each 100 ms
commit writes a small chunk (the tail). When the tail has 4,096 frames, one transaction replaces it
with one large chunk. A reader does not see a difference: a tail row is only a small chunk. The data
that a crash can lose is the same as today: what the last commit did not hold.

## 3. Test data

Generated, with a fixed seed. Ticks and volts come from Core's own `TimestampProcessor` and
`AnalogChannel`, so the bits are the ones that a real recording has.

| Set | Content |
| --- | --- |
| `typical` | 16 analog channels, 12-bit ADC, calibration with many digits. Sines, ramps, steps and near-constant inputs, with noise of 1.5 counts. A gap at some places. |
| `scaled` | As `typical`, with a user expression on each channel. |
| `wide` | 16 channels, 18-bit ADC, noise of 6 counts. |
| `random` | 16 channels of random doubles. Nothing can compress this: it is the worst case. |

## 4. Pass criteria

Load: 16 channels at 3,518 Hz = 56,288 samples each second. "One hour" is 202.6 million samples.
The computer is a Mac with an M3 Pro (12 cores).

| # | Criterion | Pass |
| --- | --- | --- |
| 1 | Size, `typical` | 4 bytes for each sample or less, all files of the recording included |
| 2 | Size, `random` | 10 bytes for each sample or less |
| 3 | Write rate | 10 x the load (563,000 samples/s) or more, in 100 ms commits. The margin is for phones. |
| 4 | Longest commit during a paced 1 x load | 500 ms or less |
| 5 | Plot of one hour, first picture | 1 s or less |
| 6 | Plot of one hour, exact lowest and highest of each part | 5 s or less |
| 7 | Export of one hour | Not slower than today |
| 8 | Export, first progress and Cancel at any time | 1 s or less each |
| 9 | Delete of one hour, time until the user can go on | 1 s or less |
| 10 | Delete of one hour, space given back | 95 % or more in 10 s, with other recordings in the store |
| 11 | Kill (`SIGKILL`) in the middle of a write, 100 times | The store opens each time. Every sample of a finished commit is there, bit for bit. Nothing else is there. |
| 12 | Round trip | Each value (bits), tick and the order come back. Also for infinities, -0.0, subnormals, repeated ticks, time that goes back, and channels that miss samples. |
| 13 | Phones | No native library that the app does not have now. No code that needs a JIT: the same code runs compiled ahead of time. |

**The gate.** A candidate passes when it meets all 13. If more than one passes, the choice is the one
with the lowest cost in complexity and in risk to existing data, not the smallest file.

## 5. Method

- Every candidate writes and reads the same generated samples.
- A uses the app's own write, plot, export and delete code. The others use the same exporter of Core.
- Each time is measured at least 3 times. The report gives the median and the range.
- The computer has other work. The report gives the load average of each run.
- Everything runs in a temporary folder. Nothing opens the app's real data folder.
