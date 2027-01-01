# Signal lab (Beta): user guide

The signal lab answers questions about a signal while you measure it, and after the test: which frequencies
are in it, how much noise it has, what happened at one moment, and how many times it was too high.

![The spectrum below the live graph](images/signal-lab/spectrum.png)

## What Beta means here

The lab, the math channels and the alarms have the mark **BETA**. Beta: the numbers were checked against simulated signals.
Results on a real board are still being confirmed. So compare an important result with another instrument.

## Open it

1. Connect a device and turn on one or more analog channels.
2. Start the stream.
3. Above the live graph, press the button with the curve (Signal lab).

The lab opens below the graph. The box at its left selects the channel. The buttons beside it select the tool.

**On a phone**, the button with the curve is below the graph, at the left of **REC**. The lab takes the place of the
graph, and one box selects the tool. It stays when you stop the stream, so you can look at the last result. With no
device, the button is there when you have kept captures. The button with the bell opens the alarms.

## Which tool for which question

| Your question | Tool |
| --- | --- |
| Which frequencies are in the signal? Is there hum of 50 or 60 Hz? | Spectrum |
| How pure is this sine? | Spectrum: THD and SNR |
| When did this frequency come, and does it move? | Spectrum: TIME |
| How strong is the vibration or the sound from 10 to 100 Hz? | Bands, in Logged Data |
| Does this peak move or grow, and was it there last month? | Peaks, in Logged Data |
| How much noise is there? What is the mean and the RMS value? | Histogram |
| What did the signal do when it went through a level? | Capture |
| How long is it from here to there? What is the difference? | Cursors |
| What is the difference between two channels, or the power? | Math channel |
| Tell me when the signal is too high. | Alarm |
| How many times was it too high in this test? | Limits, in Logged Data |
| Does this recording pass, and can I send somebody the proof? | Test, in Logged Data |

## Spectrum

- The list at the right has the largest peaks, with their frequency and their height.
- More **samples in a frame** (in the settings) show frequencies that are nearer to each other, and slower ones.
  It takes more time to fill.
- `< 0.7 Hz` in the list means: there is something slower than that. Use more samples in a frame to measure it.
  `>` before a frequency means that it is too near to half of the sample rate: use a higher rate.
- Under the list is how pure the largest peak is. **THD** has its harmonics from the second to the tenth, which `×2`,
  `×3` and so on mark in the list. **SNR** compares the peak with all that is no harmonic of it, another tone too.
  `< 0.1 %` means: no harmonic stands out, and all of them together are less than that. `—` means that the
  window hides the noise: use Hann or Blackman-Harris. Averaging makes both numbers steadier.
- `dB` shows small and large peaks together. `LINEAR` is for the heights of the large ones.
- `TIME` shows how the spectrum changes: the time to the right, the frequency up, and a bright colour for a high level. It has the
  last 30 seconds of a live signal, or the part of a recording that the plot above shows. An empty strip means that samples are
  missing. On a phone, press `dB` two times.
- **FROM** and **TO** in the settings show a part of the frequencies. Use them with `TIME` to see two tones that are near to each other,
  for example 100 to 140 Hz, and use more samples in a frame too.
- Point at the curve to read one place. For the height of a peak use the list: it is more exact than the pointer.

The window is in the settings of the spectrum:

| Window | Use it for |
| --- | --- |
| Hann | Most signals |
| Blackman-Harris | A small peak near a large one |
| Flat top | The most exact height |
| Rectangular | A signal that is 0 at both ends of the frame |

**Samples are missing.** The spectrum needs samples in a row, and a weak WiFi link loses some. When 1 in 1,000 is missing, the frame
stays short, so the picture is less fine. When 1 in 100 is missing, a new picture comes only now and then, and the lab says how
old the one on the screen is. When 5 in 100 are missing, there is no spectrum. Use USB, bring the board nearer to the access point, or use a
lower rate or fewer channels.

**False peaks.** A frequency above half of the sample rate shows at a wrong, lower place, and nothing in the samples tells
you. The Nyquist 1 does not take such a frequency away: its inputs have only a small filter against radio noise, which lets
signals of some thousand Hz pass. So at 1,000 Hz, a signal of 1,050 Hz looks like one of 50 Hz. When you are not sure, change the
sample rate: a true peak stays where it is. When you know that there is something fast in the signal, use a rate of more than two
times its frequency, or put a filter in front of the input.

## Histogram

The bars show how often each value came in the last 1, 10 or 60 seconds. The white curve is what pure noise with
the same mean and deviation looks like. Bars that leave the curve mean that there is more than noise.

## Capture

A capture is a picture of the signal around one moment, like the picture of an oscilloscope.

1. Select **CAPTURE**. The app finds a level by itself: the middle of the signal.
2. To set your own level, drag the line in the picture. The settings also have a box for it.
3. Select what fires: an edge up, an edge down, above the level, or below it.
4. The mode **Single** takes one picture and stops. **Normal** keeps the last picture until the next trigger.

A picture that you hold, or that **Single** took, stays when you look at another tool. Press the green arrow to go on.

To keep a picture, press the bookmark and then **KEEP**. A kept capture is there again after a new start of the
app. **CSV** writes it to a file.

## Cursors

Press the button with the ruler. Two lines come, and you can drag them. With the keyboard, the left and right keys move
one line, and the up and down keys change to the other one. Hold Shift for larger steps. The app shows the time between them, the
value at each one, the difference, the mean, the RMS value and the peak-to-peak value.
On a long recording a number can start with `≈`: it is from a part of the samples. The app then reads all of them,
and the `≈` goes away.

## Math channels

Press **+** beside **MATH** and write a formula with the names of the channels, for example `AI0 - AI1` or
`AI0 * AI1 / 50`. The result is a line in the graph, and each tool can use it.

- All the channels of one formula must be on one device. Two devices have two clocks.
- On a Nyquist 1, use inputs that measure at the same moment when the signal is fast: **AI4, AI8, AI10, AI12 and AI14**.
  Each other input can be one sample older than these five. The same signal on AI0 and AI4 then does not give 0 for
  `AI0 - AI4`: at 1,000 Hz, 50 Hz leaves up to 31 % of the signal, 5 Hz leaves 3 %, and a slow temperature leaves nothing that
  you can see. Two of the other inputs are at most 0.14 ms apart. The editor says it when a formula mixes the two groups. See
  [how exact the numbers are](signal-lab-accuracy.md#the-moment-of-a-sample).
- `freq(AI0, 1, 2)` gives the frequency in Hz of the pulses on AI0. A pulse counts when the signal comes from below 1 and
  goes above 2. Use it for a flow meter, a fan or a speed sensor: a water meter with 7.5 Hz for each liter a minute is
  `freq(AI0, 1, 2.3) / 7.5`. The value is the mean of the last second, and 0 after ten seconds with no pulse. Sample at
  least four times as fast as the pulses come. With fewer than three samples for a pulse there is no result.
- A recording has the channels, and not the result.
- When you delete a math channel, its alarms go too. The app asks first.

## Alarms

Press **+** beside **ALARMS**, select the channel, and give a level. When the signal goes past it, a notice comes
over the graph. It stays until you close it, and it says how far the signal went and how many times. The bell of the
app has it too, on each tab.

The **hysteresis** stops an alarm that goes on and off because of noise: the value must come back by that much
before the alarm ends. Two or three times the noise is a good start. The histogram shows how large the noise is.

An alarm can also play a sound and show a notification of your computer or phone. Both are off until you turn
them on beside **ALARMS**. There is one notification for an alarm until you close its notice, and at most one sound
in 5 seconds.

### Let an alarm do something

An alarm can **start a recording**, and it can **switch a digital output**, for example a fan at 3 V.

1. In **Channels**, set the digital channel to **OUTPUT**.
2. Open the alarm, select the channel under **SWITCH**, and its level during the alarm under **TO**.
3. **AFTER THE ALARM** says if the output switches back.
4. **NO SIGNAL** says what the output gets when the stream stops, or is silent for 5 seconds. Choose the level at
   which nothing can go wrong. Many relay boards are on at LOW.

When you switch **REC** off yourself, no alarm starts a recording again until the next **START**.

The alarm works only while the app streams. If the connection breaks or the app crashes, the board keeps the last
level. So do not use an alarm where a failure can hurt somebody or break something.

For a heater, make two alarms on one sensor, both with **Keep it** after the alarm: below 2 V to HIGH, and above
3 V to LOW.

## After the test: Logged Data

Open a recording and press the same button above its plot. The lab looks at the part that the plot shows. Zoom in,
and the numbers are of what you see. With cursors, they are of the part between them.

- **BANDS** shows the level in octaves, third-octaves or your own bands. See [below](#bands).
- **CAPTURE** finds each trigger of the recording. The two arrows go from one to the next.
- **LIMITS** lists each time that the signal was past a level: when, for how long, and how far. Click on a
  row to see the place on the plot. On a phone, then press **PLOT**, which closes the lab. Open it again for the next row.

![Each time that a recording was past a limit](images/signal-lab/limits.png)

- **TEST** says if the whole recording passes your limits. Choose a channel, press **ADD LIMIT**, and write the lowest value,
  the highest value, or both. While you write, the test says **NOT CHECKED**: press Enter to check the new limit. Then press **SAVE REPORT** for a PDF with the result, the limits and a plot of each channel. On
  a phone, that opens the share menu. The report has the serial number of the device only when you check **Serial number in report**, each time.

One sample past a limit is a **FAIL**. **INCOMPLETE** means that something could not be checked, for example a channel that is not in the
recording. The app keeps your tests, and the next recording gets the one that you used last. Digital channels can't have a limit yet.

![A recording that does not pass a test](images/signal-lab/test.png)

The lab shows a recording again as you left it.

### Bands

A machine or a sound has many frequencies that come and go. A band puts those that are near to each other into one number, which is
easier to follow than each peak.

1. Select **BANDS**. Each bar is the mean level of one band in the part that the plot shows. The white line above it is the
   highest level that the band had.
2. Click on a bar or a row. The lower graph shows how the level of that band changes with time. The line between the graphs says
   how high the band was, and when. On a phone, **TABLE** in that line shows the table, and **GRAPHS** goes back.
3. In the settings, choose **Octave**, **Third-octave** or **My bands**. Write your bands with a semicolon between them, for
   example `10-100; 100-400`.
4. `LINEAR` shows the RMS value in the unit of the channel. `dB` needs a value that is 0 dB. It is 1 until you write another one
   in the settings. For a microphone that is set up in Pa, use 0.00002.

**EXPORT CSV** in the settings writes the table to a file. The line **ALL** is the whole signal without its mean value.

- A slow band needs a longer part of the recording. At 1,000 Hz the lowest third-octave is 0.63 Hz, and it needs more than a
  minute without a gap. Zoom out when a band is missing.
- The highest band ends below half of the sample rate: at 1,000 Hz, that is the third-octave of 400 Hz and the octave of 250 Hz.
- Something faster than half of the sample rate shows in a wrong, lower band. See [false peaks](#spectrum).
- The highest level is over one frame, and the line above the lower graph says how long that is. A knock that is shorter shows lower
  than it was.
- This is not a certified sound level meter, and no standard was tested. There is no A weighting. The numbers are as good as
  your sensor and its setup in the app.

### Peaks

A peak that grows or moves can be the first sign of a worn bearing or a loose part. This tool follows each peak through the recording, and
compares it with an earlier recording.

1. Select **PEAKS**. Each line in the upper graph is the frequency of one peak. The table has the strongest peak first.
   Its frequency there is the mean one. **LEVEL** is its RMS value while it is there, and **THERE** is the part of the time that it is there.
2. Click on a line or a row. The lower graph shows how the level of that peak changes, and the text above it says between which
   frequencies it moved. On a phone, **TABLE** beside that text shows the table.
3. To compare, press the compare button of an earlier recording in the list, as you do for the plot. On a phone, choose it in the session
   viewer, and then open the lab again. The peaks of the earlier recording are dashed.
4. **CHANGE** says how much the level of the same peak changed: +6 dB is two times as high. **new** is a peak that the earlier
   recording does not have. **gone** is a peak that only the earlier one has.

**EXPORT CSV** in the settings writes the table to a file, with the numbers of both recordings.

- The lab compares the same part of the time of both recordings, as the plot shows them. Move the earlier one in the plot when its machine
  started at another time.
- Two peaks are the same one when they are less than three bins or 3 % apart. If one is also more than ten times as high (20 dB), they
  must be less than half a bin apart, or a strong new peak would be compared with weak noise beside it. So when a machine runs at
  another speed, its peaks can be **new** and **gone**. Compare recordings at the same speed and load, with the sensor at the same place.
- At each time the app follows the eight strongest peaks that are 13 dB or more above the noise. **gone** can also mean that the peak is now below that.
- In a long recording each point is the mean of some seconds, and the lab says how many. Zoom in to follow a fast change.
- Something faster than half of the sample rate shows as a false peak. See [false peaks](#spectrum).
- The app shows what changed. It doesn't know if that is good or bad for your machine.

## How exact is it?

See [how exact the numbers are](signal-lab-accuracy.md). In one line: the app adds an error that is much smaller than
that of a converter, when the signal has some cycles in the frame.
