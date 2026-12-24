# Signal lab: a 15 minute test on a real board

This test uses only the stream to the app. It does not use the SD card of the board, and it changes nothing on it.

**You need:** a board on USB, one wire, and if you have it, a signal generator. A battery of 1.5 V is a good
second signal. Do not go above the input range of the board.

**Before you start:** in the app, the mode must be **Stream to App**. Do not select a mode that logs to the device.

Write down each result. A step that does not do what it says is a finding.

**No board at hand?** A simulated one has known signals. Start it, and in the app connect by IP to `127.0.0.1`, port 9760:

```bash
dotnet run --project tools/system-test/HeadlessBench/HeadlessBench.csproj -- --board 9760
```

Nobody can touch its inputs, so do the steps with these changes:

| Step | With the simulated board |
| --- | --- |
| 1 | Turn on AI0, AI1, AI2 and AI4. The rest is the same. |
| 2 | Leave it out. |
| 3 | Do not use the table. AI0 has peaks at 29.5, 59, 88.5 and 180 Hz, each at most 0.1 Hz away. The largest is 0.9 V, at most 2 % away. DC is 2.5 V. |
| 4 | Do not touch anything. AI4 goes from 1 V to 3 V for 1 second in each 10 seconds. Select AI4, and give the level 2 V. The picture comes in 10 seconds or less. Its edge has no bounce. |
| 5, cursors | Put them on two tops of AI2 that are next to each other. It has 120 Hz, which is 8.33 ms, and a sample is there each 1 ms. So the time is 8 or 9 ms. |
| 5, `AI0 - AI4` | Start the simulated board with `--scan-late --same 50` after the port: then the peak is at 31 %. With `--same 50` alone it is 0. |
| 5, alarm | AI4 above 2 V. The notice comes in 10 seconds or less, and says 3.000 V. |
| 6 | Record 30 seconds. In **LIMITS** and **CAPTURE** use AI4 with 2 V. There are 3 times. One more or one less is also right when AI4 is at 3 V as the recording starts or ends. |

## 1. Connect (1 minute)

1. Connect the board. Turn on AI0 and AI1. Set 1,000 Hz. Start the stream.
2. Press **Signal lab** above the graph.

- [ ] The spectrum shows in less than 5 seconds.
- [ ] The graph is as smooth as with the lab closed.

## 2. An open input: the hum of the room (2 minutes)

1. Leave AI0 open. Hold the end of a wire that is in AI0 between two fingers.

- [ ] The list of peaks has a line at 60 Hz (50 Hz in Europe), at most 0.2 Hz away.
- [ ] When you let the wire go, the peak gets smaller.

## 3. A known signal (3 minutes)

*With a generator:* a sine of 100 Hz, 1 V amplitude (2 V peak-to-peak), 1.5 V offset, on AI0.

| Read | It should be | You have |
| --- | --- | --- |
| Frequency of the largest peak | 100 Hz, at most 0.1 Hz away | |
| Its height | 1.000 V, at most 2 % away | |
| DC | 1.500 V, at most 2 % away | |
| AC RMS | 0.707 V, at most 2 % away | |
| Histogram: peak-to-peak | 2.00 V, plus the noise | |

*With a battery on AI0:* the histogram shows one narrow hill. Its mean is the voltage that a multimeter shows.

A frequency that is wrong by the same part at 100 Hz and at 400 Hz comes from the clock of the board or of the
generator, and not from the lab. Write down both numbers.

## 4. Capture (2 minutes)

1. Select **CAPTURE**, then the mode **Single** in its settings.
2. Touch AI1 with the plus pole of the battery (its minus pole is on the ground of the board). Select AI1 first.

- [ ] One picture comes, with the edge at 0 s, and the status is DONE.
- [ ] You can see how the contact bounces.
- [ ] Bookmark, **KEEP**. Then **CSV**: the file opens in a spreadsheet and has the same edge.

## 5. Cursors, math and alarm (3 minutes)

1. *With a generator only:* put the two cursors on two tops of the sine that are next to each other.
   - [ ] The time between them is 10 ms, and the rate 100 Hz.
2. Add the math channel `AI0 - AI1`.
   - [ ] Its value is the difference of the two values in the list.
3. *With a generator only:* put the same sine of 50 Hz on AI0 and AI4 (a wire from one to the other), and turn AI4 on. Set 1,000 Hz.
   Add the math channel `AI0 - AI4`, and look at its spectrum.
   - [ ] The peak at 50 Hz is less than 1 % of the sine.
   - [ ] If it is not, write down its height as a part of the sine. About 31 % means that AI0 is one sample older than AI4, as
     [the firmware says that it can be](signal-lab-accuracy.md#the-moment-of-a-sample).
   - [ ] Put the wire from AI8 to AI4, and look at `AI8 - AI4`: the peak at 50 Hz is less than 1 % of the sine.
4. Add an alarm: AI1 above 1.0 V, hysteresis 0.1 V. Touch the battery again.
   - [ ] The notice comes at once, and says the highest value.
   - [ ] With the sound on, you hear it. With the notification on and another app in front, you see it.

## 6. A recording (3 minutes)

1. Turn on **REC**, and in 30 seconds touch the battery 5 times. Turn REC off.
2. Open **Logged Data**, select the recording, press **Signal lab**.

- [ ] The spectrum of AI0 has the same largest peak as live.
- [ ] **LIMITS** on AI1, above 1.0 V, hysteresis 0.1 V: there are 5 times. With a contact that bounces, there are more.
- [ ] A click on a row shows its place on the plot.
- [ ] **CAPTURE** on AI1: the arrows go through the 5 touches.
- [ ] Close the app, open it, and select the recording: the lab shows the same tool and the same limit.

## 7. As fast as it goes (1 minute)

1. Turn on all 16 channels at the highest rate that the app offers. Start, with the lab open.

- [ ] The graph and the lab stay smooth.
- [ ] The app does not say that samples are lost. If it does, close the lab and look again: write down whether it goes away.

## What to write down

The model and firmware of the board, the version of the app, the system of the computer, and each box that has no mark.

## When the test has passed

The app marks the signal lab as Beta because this test was not done yet. When each box has its mark on a real board, change
`BetaMark.Meaning` in the app and "What Beta means here" in the [user guide](signal-lab-guide.md).
