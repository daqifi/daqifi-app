# Signal lab: how exact the numbers are

Each number of the signal lab was compared with a second calculation, made with numpy from textbook
definitions, or with SciPy. The reference is the true value of the test signal where there is one, not a second
estimate. `ReferenceTests` does this again in each test run, and
[its README](../Daqifi.Avalonia.Tests/SignalLab/Reference/README.md) says how to make the reference.

The clock of the signals starts at a date of today, as that of a board does. An earlier version of the tests started it
near 0. That hid an error of up to 6.4 µs in the times of a capture: a `double` that holds a date and time has steps
of 12.8 µs.

All the signals are computed, not measured. The table is about the arithmetic of the app. The error of the
converter, the amplifier and the clock of the board comes on top of it. So does [the moment of a sample](#the-moment-of-a-sample).

## Results

"Limit" is the largest error that the test accepts. It comes from the definition or from the promise in
[signal-lab.md](signal-lab.md), and was not fitted to the result. The rate is 1 kHz unless the line says more.

### Spectrum

| Measurement | Signal | App | Reference | Error | Limit |
| --- | --- | --- | --- | --- | --- |
| Each bin, AC RMS, DC, bin width | tones and noise, 4 windows, 256 to 65,536 samples | | numpy.fft | < 1e-14 V | 1e-9 V |
| The same, mean of 4 frames and peak hold | tones and noise | | numpy.fft | < 1e-14 V | 1e-9 V |
| Frequency, worst place and phase | sine, Hann | | the sine | 0.0044 bin | 0.005 bin |
| Amplitude, worst place and phase | sine, Hann | | the sine | 0.061 % | 0.1 % |
| Frequency, worst | sine, Blackman-Harris / flat top | | the sine | 0.0001 / 0.0013 bin | 0.005 bin |
| Amplitude, worst | sine, Blackman-Harris / flat top | | the sine | 0.0016 / 0.0017 % | 0.1 % |
| Frequency, worst | sine, no window, near 0 Hz or half of the rate | | the sine | 0.28 bin | 0.4 bin |
| Amplitude, worst | sine, no window | | the sine | 1.8 % | 2 % |
| Small amplitude | 1 mV at 130.19 Hz next to 1 V, Blackman-Harris | 1.00001 mV, -63.01 dBV | 1 mV | 0.0001 dB | 0.5 dB |
| Small frequency | the same | 130.18999 Hz | 130.19 Hz | 0.00001 Hz | 0.012 Hz |
| Fundamental and 3rd harmonic | sine of 2 V, clipped at 1.5 V | 1.71141 V, 0.18422 V | Fourier integral | < 1e-6 V | 1 % |
| Fundamental and 3rd harmonic | square, 1 V | 1.27323 V, 0.42440 V | 4/π, 4/3π | 0.00002 V | 1 % |
| AC RMS | square / triangle, 1 V | 1.00000 / 0.57735 V | 1, 1/√3 | < 1e-6 V | 1 % |
| Amplitude, DC | 1 V on 1.2 V, 12 bits, 5 V range | 1.00000 V, 1.20001 V | 1 V, 1.2 V | 0.000007 V | 0.0012 V |
| Amplitude | 1 mV on 1,000,000 V | 1.00000 mV | 1 mV | < 1e-13 V | 1 % |
| Amplitude | 1 nV | 1.00000 nV | 1 nV | < 1e-19 V | 1 % |
| AC RMS | noise of 0.5 V, 200 frames | 0.5006 V | 0.5 V | 0.12 % | 1.5 % |
| Peaks | a constant, 0 V to 1,000,000 V | none | none | | |
| THD | 1 V with 10, 3 and 1 mV at 2, 3 and 5 times its frequency, 0.5 mV of noise | 1.047 % | 1.049 %, the signal | 0.002 % | 0.01 % |
| THD | square, to the tenth harmonic | 42.88 % | 42.88 %, Fourier integral | 0.004 % | 0.43 % |
| THD | sine with noise and no harmonic | none found | none | | |
| SNR | the first signal, 3 windows | 63.1 to 63.2 dB | 63.1 dB, IEEE 1057 sine fit | 0.16 dB | 0.5 dB |
| SNR | 1 V, 12 / 16 bits | 66.08 / 84.03 dB | 66.05 / 84.11 dB, step / √12 | 0.1 dB | 0.5 dB |
| SNR | noise of 10 mV, 1 / 16 frames | 37.22 / 37.04 dB | 37.02 / 37.01 dB, IEEE 1057 sine fit | 0.2 dB | 0.5 dB |
| A small harmonic | 10 mV in noise of 50 mV, 64 frames | 9.91 mV | 10 mV | 0.9 % | 3 % |
| THD + noise | the first signal, in dB below the peak | 39.58 dB | 39.57 dB | 0.02 dB | 0.1 dB |
| Recording, mean of frames | tone and noise with two gaps | 16 frames | numpy.fft | < 1e-9 V | 1e-9 V |
| Spectrum over time, 20 cells | tone from 50 to 250 Hz in 100 s, with a gap | | numpy.fft | < 0.00001 dB | 0.0001 dB |
| Spectrum over time, 40 cells of two ranges | the same, 60 to 130 Hz, and 20 to 400 Hz logarithmic | | scipy.signal.spectrogram | < 0.00001 dB | 0.0001 dB |
| Spectrum over time, frequency | the same, at 5 times | | the tone then | 2.0 Hz | 3 Hz: a row, and what the tone moves in a column |
| Level in octaves and third-octaves | 5 tones of 10 mV to 1 V, each in the middle of a band | | the tones | 0.0019 % | 0.1 % |
| Level of a band beside a tone | the same, at 1 V | 1.9 mV, 51 dB below the tone | 0 V | 1.9 mV | 6.2 mV, the Hann window |
| Level in 29 third-octaves | noise of 1 V and a tone, 524 s | | numpy.fft of the whole signal | 1.8 % | 4 standard errors |
| Level in 13 third-octaves above 20 Hz | the same | | scipy.signal.butter, order 8 | 0.5 % | 2 % and 4 standard errors |
| Level in 4 bands of a user | the same | | scipy.signal.welch | < 1e-14 V | 1e-6 V |
| Frequency of 3 peaks that move over 5 minutes | 50.3 Hz, 120 to 150 Hz and 260.7 to 245.7 Hz, with noise | | the tones | 0.033 Hz | 0.049 Hz, 0.05 bin |
| Level of these peaks | the same, 0.07 to 0.7 V RMS | | the tones | 0.9 % | 2 % |
| Frequency of a peak in one frame | the same | | scipy.signal.zoom_fft | 0.022 Hz | 0.049 Hz, 0.05 bin |
| Level of a peak in one frame | the same | | scipy.signal.zoom_fft | 0.16 % | 1 % |
| Recording at two rates | 6000 samples at 1 kHz, 4000 at 500 Hz | 77.70000 Hz | 77.7 Hz | < 1e-8 Hz | 0.05 Hz |
| Sample rate | 3518 Hz | 3518.0001 Hz | 3518 Hz | 0.0001 Hz | 0.0003 Hz |
| Sample rate | 1 kHz, times with 30 % jitter | 999.984 Hz | 1000 Hz | 0.016 Hz | 0.073 Hz |

### Statistics, histogram, cursors

| Measurement | Signal | Error | Limit |
| --- | --- | --- | --- |
| Mean, standard deviation, RMS | 18 signals: 1 to 204,800 samples, 1 nV to 1,000,000 V, 12 and 16 bits | < 1e-13 V | 1e-12 of the range |
| Minimum, maximum, peak-to-peak | the same | 0 | the last two digits |
| Counts of the histogram | noise, 12-bit and 16-bit noise, clipped sine, 1 mV on 1,000,000 V | 0 | 0 |
| Values, difference, mean, RMS, peak-to-peak between cursors | noisy sine with a gap, 5 places | < 1e-15 V | 1e-12 V |

The standard deviation divides by n − 1. For one sample the app shows 0.

### Capture, trigger, alarm, math

| Measurement | Signal | App | Reference | Error | Limit |
| --- | --- | --- | --- | --- | --- |
| Frequency | sine, 50.05 Hz, 1000 samples | 50.04997 Hz | 50.05 Hz | 0.00003 Hz | 0.0002 Hz |
| Frequency | sine, 320.7 Hz (3.1 samples in a cycle) | 320.75 Hz | 320.7 Hz | 0.05 Hz | 0.64 Hz |
| Frequency | sine of 10.37 Hz with 5 % noise | 10.390 Hz | 10.37 Hz | 0.02 Hz | 0.08 Hz |
| Time zero | sine, 50.05 Hz, level near its top | | true crossing | 0.017 ms | 0.035 ms |
| Trigger places, 12 cases | noisy, 12-bit and pulse signals | | direct search | 0 | 0 |
| Alarm count and extreme, 12 cases | the same | up to 625 | direct search | 0 | 0 |
| Times past a limit in a recording, 10 cases: start, end, sum, farthest | the same, and a noisy sine with 3 gaps | | direct search | 0 | 0 |
| Trigger places in a recording, 12 cases | the same | | direct search | 0 | 0 |
| 25 formulas of 40 samples each | functions, powers, division by 0 | | numpy | < 3e-16 | 1e-12 |
| Text of a value | 1 nV to 100 MV, both signs, with and without a unit | 4 digits | the value | half of the last digit | half of the last digit |

## What the numbers do not tell

**Spectrum**

- **A sine needs some cycles in the frame.** Below 3 bins (4 with Blackman-Harris, 5 with flat top) the app
  shows `< limit` and no amplitude. The same number of bins below half of the sample rate it shows `> limit`.
  A longer length moves both limits.
- **The list of peaks and the pointer show two different things.** The list computes the true height of the
  sine between two bins. The pointer shows the height of one bin, which for a sine half way between two bins
  is lower: 1.4 dB with Hann, 0.8 dB with Blackman-Harris, 0.01 dB with flat top, 3.9 dB with no window.
- **dBV is of the RMS value.** A sine of 1 V has a peak of 1.000 V and -3.0 dBV.
- **Two sines need space.** When they are 2 bins apart or less (4 with Blackman-Harris, 5 with flat top), the
  app shows one peak, and its numbers are of both together. Up to twice that distance they still change each
  other's numbers.
- **A peak must be 13 dB above the noise.** A smaller one is in the curve and not in the list.
- **A small peak next to a marked one can be false.** With Blackman-Harris and flat top, a sine that is too
  slow or too fast can add a peak that is 86 dB or more below it.
- **Clipping, squares and triangles have harmonics.** They are real parts of the signal. Those above half of
  the sample rate come back at wrong, lower frequencies, and nothing in the samples shows that.
- **One frame of noise is an estimate.** The AC RMS of one frame of 4096 samples varies by 1.5 %. The mean of
  more frames is better.
- **AC RMS of a single pulse depends on its place in the frame**, because a window gives less weight to the
  ends. At the end of the frame it can be 0. The histogram has the exact RMS of each sample.
- **No window is not for frequencies.** Without a window the frequency can be wrong by 0.3 bin near 0 Hz.
- **A band is not a filter of an instrument.** Its ends are sharp, and those of a filter of IEC 61260 are not. For noise the two gave
  nearly the same levels here. A tone that is near the end of a band is in one band here, and in two with a filter.
- **A tone at the end of a band is in two bands**, when it is nearer to the end than two bins. The power of the two together is right.
- **A peak over time is a mean.** In a long recording each point is of some seconds. A peak that moves more than a bin in that time is
  lower and wider there than it was, and a very fast one can get lost. Zoom in, or use fewer samples in a frame.
- **Two parts of a recording with rates that differ by less than 0.5 %** are put together with one rate.

**Statistics**

- They are of the samples and not of whole cycles. The mean of a sine of 1 V over 2.5 cycles is not 0 V.
- The curve in the histogram is a density times the width of a bin. When the noise is smaller than a bin, its
  top is higher than the bar: up to 17 % more at a deviation of half a bin.

**Capture**

- The frequency needs three samples in each cycle. With fewer the app shows `—`. Use the spectrum there.
- A signal that goes up two times or more in each cycle, with fewer than 10 samples in a cycle, also shows `—`: its
  samples can be those of a faster sine.
- The time zero is on a straight line between two samples. With 20 samples in a cycle the error is below
  0.04 of a sample.

## What is not tested here

- The curve of the normal distribution and the places of lines and labels on the screen: read, not measured.
- Recordings of more points than the plot holds, whose numbers have a `≈`.
- A real board.

## The moment of a sample

All the values of one frame have one time. On a Nyquist 1 they are not all from that time. This comes from reading the
firmware (v3.10.0) and [its own description](https://github.com/daqifi/daqifi-nyquist-firmware/blob/v3.10.0/docs/ADC_HW_SEMANTICS.md).
It was not measured on a board: [step 5 of the board test](signal-lab-board-test.md) does that.

- **AI4, AI8, AI10, AI12 and AI14** have a converter each. They measure on the tick, and their values are in the frame of
  that tick.
- **The other inputs** share one converter. It measures them after the tick, one after another: the first one 12 µs after it, and
  each one that is on 14 µs after the one before. The board makes the frame while this goes on, so the frame has their
  values of the tick before.

| Two inputs with the same signal | Time between them | Left of 5 Hz | Left of 50 Hz | Left of 200 Hz |
| --- | --- | --- | --- | --- |
| Two of the five | 0 | 0 | 0 | 0 |
| Two of the others, next to each other in the scan | 0.014 ms | 0.04 % | 0.4 % | 1.7 % |
| Two of the others, the farthest apart (AI9 and AI5, all 16 on) | 0.138 ms | 0.4 % | 4.3 % | 17 % |
| One of each, at 4,000 Hz | up to 0.24 ms | 0.7 % | 7.5 % | 30 % |
| One of each, at 1,000 Hz | up to 0.99 ms | 3.1 % | 31 % | 116 % |
| One of each, at 500 Hz | up to 1.99 ms | 6.2 % | 61 % | 190 % |

"Left" is the largest value of the difference, as a part of the amplitude of the signal. For a sine of f Hz and a time of T it is
2 sin(π f T).

It changes no result of one channel: a spectrum, a histogram or an alarm uses only samples with equal steps between them.
It changes a math channel or a comparison of two channels, and the time of a capture by up to one sample.

`HeadlessBench --board 9760 --scan-late --same 50` is a simulated board that does this. With it, `AI0 - AI4` has a peak of 0.309 V
for a signal of 1 V at 1,000 Hz, and `AI4 - AI8` has none.
