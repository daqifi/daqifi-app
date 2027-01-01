# Signal lab: design

The signal lab lets a user examine a signal in the app: spectrum, histogram, statistics, math
channels, cursors, triggered capture and alarms. This document says how it works, what it must
achieve, and what was measured. The pass criteria were written before the code.

For a person who uses it: [the user guide](signal-lab-guide.md). To try it on a board:
[a test of 15 minutes](signal-lab-board-test.md). Not built yet, and waiting for a decision:
[math channels in a recording](signal-lab-recorded-math.md).

## How it fits in the app

```mermaid
flowchart LR
  DEV["Device thread"] -- "ILogger.Log: copy one value" --> RING["SampleRing for each channel"]
  DEV --> REC["LoggingManager, database (no change)"]
  RING --> WORK["Lab worker thread"]
  WORK --> MATH["Math channels"] --> RING
  WORK --> RES["Spectrum, histogram, trigger, alarms"]
  RES -- "one finished frame" --> UI["UI thread: draw only"]
  MATH -- "computed samples" --> PLOT["Live graph"]
```

Five rules hold the design together:

1. **The device thread only copies.** The lab is one more `ILogger`. For a sample it writes a value
   and a time to a ring buffer. It makes no object, does no maths, and never waits for the UI thread.
2. **One worker thread does the maths.** Spectra, histograms, math channels, triggers and alarms all
   read the rings. The rings keep the past, so a trigger that is found some milliseconds late is still
   exact to one sample.
3. **The UI thread only draws.** The worker publishes a finished frame that does not change. The view
   draws the newest one and drops the others.
4. **A new scale is a new start.** Volts and scaled values of one channel are never in one result.
5. **The computation knows nothing about the app.** It is in `SignalLab/Analysis`, with no Avalonia, no
   channel and no device types, so that a test can give it a known signal.

### The spectrum

- Real FFT of 256 to 65,536 points. Windows: Hann (default), Blackman-Harris, flat top, rectangular.
- Averaging: none, exponential (power), and peak hold. With peak hold, AC RMS is that of the newest frame.
- An FFT needs samples at equal intervals. The device time of each sample gives the rate and shows a
  gap. A frame that contains a gap is not transformed: the view says how many samples it waits for. When gaps come
  again and again, it says that samples are missing and how old the picture is. The measurement below shows why.
  The length of the gaps gives the share of the samples that is missing. When the clock jumps or the rate changes, it gives no number.
- A peak is interpolated between bins, so the readout is finer than the bin width.
- `Harmonics` tells how pure the largest peak is. THD has the harmonics to the tenth one or to half of the sample rate.
  A harmonic counts when it has 4 times the power of the noise beside it and of the side lobes at its place, and is less than
  one bin from that place. Another tone near it is part of the noise. When none does, THD is an
  upper limit. The noise is all the rest: the bins under a tone get the noise of the bins beside them. A harmonic above
  half of the rate folds back to another frequency, and is in the noise. With peak hold there are no such numbers.
- `Spectrogram` keeps how the spectrum changes: 600 columns of 50 ms for live samples, or 600 columns for the part of a
  recording. A cell has the highest power of its frames and bins, not the mean, so a short sound stays. The frames are without
  the average. A frame is at the time of its middle, so with 4,096 samples at 1 kHz the newest column is 2 s old. A live signal
  gets at most 20 frames in a second: at a high rate with a short frame, what is between two frames does not show. A recording
  has no such holes.
- The user can give the lowest and the highest frequency. The 256 rows of the picture then share that range, so two tones that
  are in one row of the whole picture can be two lines. The frames decide how near two tones can be: a range shows no more detail
  than the bins have. The curve has the same range. The numbers and the list of peaks are of all frequencies.

**Lost samples.** On a weak WiFi link, some frames of the stream do not come. The simulated board lost a part of the frames, each
one by chance, and the bench counted the pictures (state `signal-lab-link`, 4,096 samples in a frame, 40 s at 1,000 Hz and 240 s at 100 Hz):

| Lost | Rate | Pictures in a second | Time with a picture of the last second | Longest wait | Samples in a frame |
| --- | --- | --- | --- | --- | --- |
| 0 | 1,000 Hz | 15 | 100 % | 0.4 s | 4,096 |
| 0.1 % | 1,000 Hz | 12 | 100 % | 0.7 s | 512 (largest 2,048) |
| 1 % | 1,000 Hz | 1.5 | 54 % | 9 s | 256 (largest 512) |
| 5 % | 1,000 Hz | 0 | 2 % | all of it | none |
| 0 | 100 Hz | 15 | 99 % | 2.6 s | 4,096 |
| 0.1 % | 100 Hz | 11 | 80 % | 5 s | 512 (largest 2,048) |
| 1 % | 100 Hz | 1.2 | 14 % | 34 s | 256 (largest 512) |
| 5 % | 100 Hz | 0 | 0 % | all of it | none |

So at 1 % the spectrum hardly works, and at 5 % there is none. This is not measured with a real board. If its link loses frames in
groups, the spectrum works better than this at the same percentage.

### The histogram and the statistics

- They look at the last 1, 10 or 60 seconds. Mean, standard deviation, RMS, minimum, maximum and
  peak-to-peak are of the same samples as the bars.
- A bin is a whole number of converter steps wide. With other widths a flat signal looks like a comb.
- The white curve is the normal distribution with the same mean and deviation. Bars that leave the curve
  show that the variation is more than noise.

### The triggered capture

- The detector looks at each sample, so an edge is not lost. The rings hold the past, so the samples from
  before the trigger are there when it fires.
- After an edge the signal must go back past the level by the hysteresis before the next one counts.
  Without a level the trigger uses the middle of the signal, and 5 % of its height as the hysteresis. It
  follows the signal while it waits, so it also finds a pulse after a flat line.
- When samples are lost in a capture, its line has a gap there, and the frequency is of the longest part without one.
- The time zero is the place where the signal meets the level, interpolated between two samples.
- A capture never joins two runs, and it has only the channels of one device: two devices have two clocks.
- When the signal fires faster than the user can see, some triggers are left out, but no picture is old.
- The user can keep a capture, or write it to a CSV file. A kept capture is one file in the folder `Captures` of
  the app data, with the names, colours and units that it had. It opens also when its channels are off, says
  KEPT, and the play button goes back to the stream.

### The cursors

- One overlay (`CursorOverlay`) serves the live graph, the plot of a recording, and a capture. It lies over
  the plot, so a drag draws two lines and not the plot again. Only the lines take the pointer.
- A cursor goes to the nearest sample. So the time and the values are of the same samples.
- On the live graph the cursors hold the picture, as Pause does. Follow live takes them away.
- A long recording is not held in full. The numbers start with a `≈`, from the points of the plot. A and B have it only where the plot has no sample at the cursor.
  When the cursors rest, the app reads all the samples between them, one line after the other, and the `≈` goes away.
  A new place of a cursor stops that read. Each line reads the rows of the part once, at about 9 million rows in a
  second on a Mac. So all 16 lines of 1 hour at 1 kHz need about 2 minutes (an estimate), and 10 minutes with 4 lines
  about 1 second.

### The alarms

- An alarm has a level, a side (above or below) and a hysteresis. It looks at each sample, so a pulse of
  one sample raises it. It ends when the value came back past the level by the hysteresis.
- The alarms work in each stream, also while the panel is closed and while another tab shows.
- The notice is over the live graph and in the notifications. It is red while the signal is past the level
  and amber after that. It stays until the user closes it, with the farthest value, the time and the count.
- An alarm uses one entry in the notifications, however many times it comes.
- An alarm on a channel that is off waits for the channel. The alarms are kept between runs of the app.
- An alarm can also make a sound and show a notification of the operating system. Both are off by default.
  `AlarmSignals` lets out at most one sound in 5 s, and one notification for an alarm until the user closes
  its notice, only while the app is not in front. Each platform does the rest through `IAlarmSignaler`.
- An alarm can start a recording, and it can switch a digital output (`AlarmOutputs`). The rules are in Core
  (`OutputRuleSet`): the worker thread gives them each sample, and the UI thread drives the pin, as a click in Channels
  does. So the level that the app shows, and sends again after a reconnect, is the one of the alarm.
- When the user switches REC off during a stream, no alarm starts a recording again until the next stream: a signal with
  noise would switch it on at once. The row of the alarm says so. A recording that ends at its planned length holds nothing.
- What an output does when nobody looks after it:

  | What happens | The output |
  | --- | --- |
  | The stream stops, the user disconnects or quits, the alarm or its channel is turned off | gets the level for **NO SIGNAL**, before the disconnect |
  | No sample for 5 s, or an error in the alarm | the same; the next sample starts the alarm again, but not after an error |
  | iOS suspends the app, about 30 s after the user leaves it | the same, just before |
  | The connection breaks | keeps its last level, because no command gets there. The app tells the user which output |
  | The app crashes, or the computer stops | keeps its last level. The next stream corrects it with its first sample |
  | The board restarts | is an input, and the app does not make it an output |

- The app never makes an input an output for an alarm. It switches an output at most two times in a second.

### A recording

- The lab below the plot of a recording has the spectrum, the bands, the histogram, the triggers, the limits and a test. It
  looks at the part that the plot shows, or at the part between the cursors.
- It reads each sample of that part from the database. The points of the
  plot are not enough: the plot of a long recording has only some of the samples, and a spectrum of
  those has frequencies that are not in the signal.
- The spectrum has no longest part. It looks at the samples in blocks: one time for the gaps, which decide the length of a frame
  (`SampleParts`), and one time for the frames (`FrameCutter`). Up to 4,194,304 samples (70 minutes at 1 kHz, 67 MB) stay in
  the memory, so the second time and each other setting need no read. The histogram has the first 4,194,304.
- The spectrum is the mean of frames that overlap by a half (the method of Welch). A frame never goes
  across a gap. When the parts between the gaps are too short, the frames are shorter, so that at least 80 % of the
  samples are in the spectrum. A line in the lab says how many are not. The last frame of a part ends with
  its last sample.
- With the highest values and not the mean, AC RMS is still that of the signal. The highest values of the bins are of
  many times, and no signal has them all.
- **The bands** (`RecordedBands`) have the level in octaves, in third-octaves, or in the bands that the user wrote, for each part of a
  recording. The places of the octaves are those of IEC 61260-1 with its base-10 system: the middles are 1000 Hz × 10^(n/10). The
  level is the sum of the bins of the band, with a Hann window and frames that overlap by a half. A bin at the end of a band gives the
  share that is inside, so bands that touch have all of the power between them, one time.
- Each band has 8 bins or more, and its slowest tone has three cycles in a frame. So a slow band needs a long frame, and in a long frame
  a fast band would lose its time. There are at most five lengths of a frame, each four times the one before it, and a band
  has the shortest one that is enough. All the bands are of the same samples. One pass over the samples makes all of them.
- These are not the filters of IEC 61260. The ends of a band are sharp, and the response was not tested against that standard. There is no
  weighting (A or C), and the sensor and the amplifier are in the numbers. So the app says that it is not a certified sound level meter.
- A band that does not fit is not there. For the bands of the user, a line says which ones and why.
- **The peaks over time** (`PeakTracks`) are those of the spectrum, with the same window and length of a frame. The part is cut into at most
  400 moments of the same time. Each one has the mean spectrum of its frames, and the peaks of that by the rules above. Then each peak
  is joined to the peak of the moment before it that is nearest, with the nearest pairs first. It can move by three bins or by 3 % of
  its frequency. A peak that moved is expected to go on as it did, for up to eight moments, so two lines that cross
  are not taken for each other. A peak that was away for longer goes on at the place where it was. A peak that is in fewer than three moments or in less than 2 % of
  the recorded time is noise, and is left out. A moment counts by its samples, so a short part between two gaps counts as long as it is.
- A recording to compare with is the one of the plot (`ComparedPart`, from `RecordingComparison`): the same channels by the same rules, and
  the same part of the time with the shift that the user gave. Its peaks are joined to those here by their mean frequency, with the same
  limit. Two that are more than half a bin apart must also be within a factor of ten in level (`TimesToChange`). The table has 12 peaks of each recording, but the search uses all of them, so that a weak one is not called new. The levels are
  RMS values of sines, which do not depend on the length of a frame, so two sample rates can be compared. A line says when the widths of
  the bins differ.
- On the phone the lab takes the place of the plot in the session viewer, and looks at the part that the
  plot showed.
- The triggered capture finds **all** the triggers of the part, and two buttons go from one to the next. The
  search looks at each sample, in blocks, so the part can be as long as the recording. The rule is that of a
  live capture, with two differences: the automatic level and hysteresis are of the whole part, so one spike
  can hide a small signal until the user gives them, and a capture near
  the start or a gap is shorter, where a live one waits.
- A line on the plot shows which trigger it is. When the user drags the level or zooms, the picture stays at
  the trigger that is nearest to the one that it showed.
- The search keeps the first 100,000 triggers and says so when there are more.
- The limits tool lists each time that the signal was past a level: when, for how long, and its farthest
  value. The rule is that of a live alarm, and the level starts as the one of the alarm of that channel. A
  time ends at a gap, because nobody knows what the signal did there; the table shows it with `≥`. A gap is more
  than 20 times the usual interval. When a WiFi stream lost some samples, the lab takes it that the signal
  stayed where it was: an hour past a limit is one line, and not one for each lost packet. The table
  has the first 10,000 times, and the sums are of all.
- The test says whether the recording passes the limits of the user. See [the next part](#a-test-pass-or-fail).
- A bin has the same frequency in each frame. So when the sample rate changes in the part, the spectrum is of
  the rate that most of the samples have, and the lab says how many samples are left out.
- When a part has more samples than the lab reads, a line in the lab says which ones are in the result.
- The lab shows a recording again as the user left it: the tool, the channel, the trigger, the limit and the
  settings of the spectrum. `SignalLabRecordings.json` has the last 200 recordings. It is not in the database:
  to look at a recording does not change it. The part of the plot and the cursors are not kept. A new recording
  starts with the last settings, without the levels of another channel.
- `IRecording` is the only place that knows how a recording is stored. It asks
  `ChannelRangeReader`, which knows how a recording is stored. That gives one page of samples after the other, and opens the
  recording only one time.

### A test: pass or fail

A test is a name and, for each channel, a lowest value, a highest value, or both. The user makes it one time and uses it
on each recording. A person may ship a product because the app says PASS, so these rules decide:

- It checks **each sample of the whole recording**, wherever the plot and the cursors are. A pass of the part that
  happens to show would look like a pass of the recording.
- One sample past a limit is a FAIL. A value that is equal to the limit is not past it. There is no hysteresis.
- PASS needs each channel of the test, checked, in a complete recording. When a channel is not in the recording, has another
  unit or no samples, or when the import of the recording stopped, and nothing failed, the result is INCOMPLETE.
- Missing samples do not change the result, because a WiFi stream often has some. The result says how long the time is that
  nobody checked.
- A new limit takes the old result away at once.
- A limit belongs to a channel by its name. When two devices have that name, the device that the limit was made on
  decides. So one test serves each board, and a recording of two other boards is INCOMPLETE.
- A test for two boards needs both. The table calls them Board 1 and Board 2 and shows their serial numbers, and the report has the
  same names. One of them can be another board than the one in the test, but not both, because nobody could tell which is which.
- A value has six digits, or all of them when six would hide on which side of the limit it is.

`RecordedTest` has these rules, and `LimitTests.json` has the tests. The report is a PDF that `TestReport` draws with Skia, which is
in each head already. Its plots have the lowest and the highest sample of each of 600 columns, so the sample that failed is
always in the picture. It has no serial number unless the user checks the box for it, because a report is often sent to others.
The box is off again after each saved report. A name in Chinese or Japanese makes the file about 10 MB, because the whole font of the system goes into it.

In `SignalLabRecordings.json` the tool is the limits, with a mark that it was the test: an older app would take a name that
it does not know for a damaged file. For the bands it is the spectrum, with a mark of its own.

### What stays, and what the app says

- A tool that does not show computes nothing, and its last picture stays. A capture that is held or that Single took
  waits for the user, also when its channel goes off for a time.
- The channel that the user chose comes back when it goes on again. A math channel with another formula is the same signal.
- `SignalLab.json` has the settings, the alarms and the math channels. The app moves a damaged file to another name, and
  does not write over a file that it could not read. Two copies of the app have one file: the last one that saves wins.
- An error in one task stops that task only. The tool, the alarm or the math channel then says that it stopped.
- On the phone the lab and the notices of the alarms are there also after the stream. A disconnect closes the lab.

### Signals that are too slow for the frame

- A frame with only some cycles of a sine cannot tell that sine from DC. What comes out depends on where in
  its cycle the frame starts. So a peak below bin 3 (bin 4 with Blackman-Harris, bin 5 with flat top) has no
  frequency and no amplitude: the app shows it as "slower than" that limit. A longer frame measures it.
- The same is true near half of the sample rate, where a sine and its mirror image lie over each other. There
  the app shows "faster than" a limit, which is the same number of bins from the end.

### Math channels

- The text of a math channel uses the same reader as the SCALING box (`ScaleExpressionReader`), so
  `^`, `pi`, the functions and the error messages are the same. The names are the channels: `AI0 - AI1`.
- A name means the value after the scale expression of that channel: what the graph shows.
- All the inputs of one math channel are on one device. Two devices have two clocks, and a difference
  between them would look correct and be wrong.
- A math channel stays on its device while that one has a channel on. The editor has a box for the device
  when there are two or more.
- `freq(channel, low, high)` is the one function that looks back: `PulseFrequency` changes the samples of that input to a
  frequency before the formula gets them, so the formula itself stays a function of one frame.
- **A math channel is not recorded.** The recording keeps the real channels, and the app can compute the
  math channel again from them. A wrong formula can then be corrected after the test. The UI says this.

#### Why a math channel has one device

A difference between two boards would look correct and be wrong, for two reasons that the app cannot see:

- **The start.** The first sample of a board gets the clock of the computer when its message arrives. Each later
  sample is counted from there with the clock of the board. So the two time axes differ by the difference of the
  two arrival times. Over USB that is some milliseconds. Over WiFi it can be much more.
- **The drift.** Nothing aligns the two clocks after the start. Two crystals that differ by 50 parts in a million
  are 3 ms apart after a minute and 180 ms after an hour. (50 is an example. It was not measured on two boards.)

What that does to a difference of two equal sines of amplitude A and frequency f, with an error t in the time:
the result is not 0, it is a sine of amplitude `2 A sin(pi f t)`.

| Signal | 1 ms | 5 ms | 50 ms |
| --- | --- | --- | --- |
| 0.1 Hz | 0.06 % | 0.3 % | 3 % |
| 1 Hz | 0.6 % | 3 % | 31 % |
| 50 Hz | 31 % | 141 % | 200 % |

So it is useful only for signals that change in seconds, such as temperatures.

To do it correctly, one of these is necessary:

1. Both boards see one shared edge at the start and again at the end. The app finds it in each stream and
   corrects the start and the drift. This needs a wire and no change of the firmware.
2. The boards share a clock or a start signal. This needs the firmware and the hardware.

Then the samples of one board are interpolated at the times of the other one, because the boards do not
sample at the same moments.

### What was there before

- `ScaleExpressionReader`: used again, with more than one name.
- `ILogger`, `PlotLogger.Log`: used as they are. The math samples go into the live graph through them.
- "Trigger" and "Cursor" in the code are database triggers and mouse pointers. There was no triggered
  capture and no measurement cursor.
- `VisibleRangeStats` has minimum, maximum and mean of logged data. It has no RMS.

## Pass criteria of the proof of concept

Written on 2026-12-23, before the code. All measurements are Release builds on one Mac with no board.
"Load" is 16 analog channels at 1 kHz from a thread that stands in for the device.

| No. | What | Pass if |
| --- | --- | --- |
| N1 | FFT against a direct DFT, random input | largest difference ≤ 1e-9 of the largest value |
| N2 | Sine in the centre of a bin, each window | amplitude error ≤ 0.1 % |
| N3 | Sine between two bins, any position | Hann: frequency error ≤ 0.05 bin and amplitude error ≤ 1 %. Flat top: amplitude error ≤ 0.2 % |
| N4 | Two sines, 1 V and 1 mV, Blackman-Harris | the small one is found, and is correct to 0.5 dB |
| N5 | White noise, 200 averages | power in the band correct to 3 % |
| N6 | `AI0 - AI1` and `sqrt(AI0^2 + AI1^2)` | one output for each frame, the same time, error ≤ 1e-12 |
| T1 | Load, device thread | 100 % of the samples reach the lab. Mean cost ≤ 1 µs for a sample, 0 bytes of memory. No call over 50 ms |
| T2 | Load, UI thread, with the spectrum open | the lab's own work: median ≤ 3 ms for a redraw and ≤ 10 % of the time. The live graph keeps ≥ 90 % of its redraw rate |
| T3 | Load, worker | ≤ 15 % of one core |
| T4 | The limit of the board, 16 channels at 3518 Hz | 100 % of the samples reach the lab |
| R1 | The same input recorded with the lab off and with it on | the same rows, values and times in the database, and no math channel in it |
| L1 | Spectrum response | ≥ 10 frames in a second with 4096 points at 1 kHz |
| L2 | Look: desktop at 1440 x 900 and at the minimum size, phone upright and on its side | nothing is cut off or covered; text uses the design tokens (contrast ≥ 4.5:1) |

If one fails, the work stops, and this document says which number and what must change.

## Results

Measured on 2026-12-23 with synthetic signals. **All the criteria pass.**

| No. | Result |
| --- | --- |
| N1 to N6 | pass; each one is a unit test (`Daqifi.Avalonia.Tests/SignalLab`) |
| T1 | 100 % of 1,127,424 samples; 0.08 µs for a sample; 0 bytes in the steady state (8 kB one time, at the start); longest call for 1024 samples 9 ms |
| T2 | median 0.3 ms for a redraw, 0.6 % of the time; the live graph redraws 8.1 times a second with the lab closed and 16.5 with it open |
| T3 | 0.6 % of one core (3.2 % in an earlier run) |
| T4 | the T1 numbers are at 16 channels x 3518 Hz. The UI thread with 4 math channels, 4 alarms, a recording and each tool at its largest setting: 95 % of its turns ≤ 13 ms, 26 % of the time (22 % with the lab closed), 28 redraws of the graph in a second. That is without the drawing itself |
| R1 | 128,032 rows equal; the session has the 16 channels of the device only |
| L1 | 15 spectra a second |
| L2 | pass at 1440 x 900, 720 x 480, and on the phone at 384 x 800, 820 x 360 and 360 x 640; lowest contrast of a text token 4.57:1 |

Each number was also compared with a second calculation in numpy: [signal-lab-accuracy.md](signal-lab-accuracy.md)
has the errors and the known limits.

To measure again: the states `signal-lab` and `signal-lab-look` of `tools/system-test/HeadlessBench`. For the time of
the UI thread, `signal-lab` with `--draw-nothing`; for a screen, `--window maximum`.

What these numbers do not show:

- The bench has no real window. It draws in memory and sets its own pace, so the redraw rates compare
  "lab open" with "lab closed", and are not the rate on a screen. T2 says that the lab does not slow the
  graph, not that it makes the graph faster.
- No board and no phone took part. The phone view was drawn at phone sizes on a Mac.
