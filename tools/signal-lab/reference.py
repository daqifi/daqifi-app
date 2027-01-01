#!/usr/bin/env python3
"""Computes what the signal lab must show, from textbook definitions, with numpy and SciPy.

The result is Daqifi.Avalonia.Tests/SignalLab/Reference/reference.json, which ReferenceTests.cs reads.
Nothing here is a copy of the C# code. The order of preference for a reference value is:
the number that the signal was made with, then a formula from a textbook, then a direct numpy search.

Run:  /usr/bin/python3 tools/signal-lab/reference.py
"""
import json
import math
from datetime import datetime
from pathlib import Path

import numpy as np
import scipy.signal

TICKS = 10_000_000  # The device time counts 100 ns.
OUT = Path(__file__).resolve().parents[2] / "Daqifi.Avalonia.Tests/SignalLab/Reference/reference.json"
LSB12 = 5 / 4096
LSB16 = 10 / 65536


# ---- Signals. ReferenceTests.cs makes the same ones from the same description. ----

def uniform(seed, count):
    """SplitMix64: a noise source that is a few lines in any language."""
    with np.errstate(over="ignore"):
        z = np.uint64(seed) + np.arange(1, count + 1, dtype=np.uint64) * np.uint64(0x9E3779B97F4A7C15)
        z = (z ^ (z >> np.uint64(30))) * np.uint64(0xBF58476D1CE4E5B9)
        z = (z ^ (z >> np.uint64(27))) * np.uint64(0x94D049BB133111EB)
        z ^= z >> np.uint64(31)
    return (z >> np.uint64(11)).astype(float) * 2.0**-53


def gaussian(seed, count):
    u = uniform(seed, 2 * count)
    return np.sqrt(-2 * np.log(1 - u[0::2])) * np.cos(2 * np.pi * u[1::2])


def sine(a, f, phase=0.1, slope=0.0):
    """`slope` is in Hz for each second."""
    return {"kind": "sine", "a": a, "f": f, "phase": phase, **({"slope": slope} if slope else {})}


def shape(kind, a, f, phase=0.1):
    return {"kind": kind, "a": a, "f": f, "phase": phase}


def noise(rms, seed):
    return {"kind": "noise", "a": rms, "seed": seed}


def spike(a, at):
    return {"kind": "spike", "a": a, "at": at}


def signal(count, *parts, rate=1000.0, dc=0.0, clip=0.0, step=0.0, missing=(), jitter=0.0, then=None):
    """`phase` is in cycles. `missing` has [first, count] pairs. `jitter` is a part of the sample interval.
    `then` is [count, rate]: the rate changes after `count` samples."""
    return dict(count=count, rate=rate, parts=list(parts), dc=dc, clip=clip, step=step,
                missing=[list(m) for m in missing], jitter=jitter, then=list(then or []))


SIGNALS = {}


def times(s):
    t = np.arange(s["count"]) / s["rate"]
    if s["then"]:
        more, rate = s["then"]
        t = np.concatenate([t, s["count"] / s["rate"] + np.arange(int(more)) / rate])
    return t


def make(name):
    s = SIGNALS[name]
    t = times(s)
    x = np.full(len(t), float(s["dc"]))
    for p in s["parts"]:
        if p["kind"] == "noise":
            x += p["a"] * gaussian(p["seed"], len(t))
        elif p["kind"] == "spike":
            x[p["at"]] += p["a"]
        else:
            cycles = p["f"] * t + p["phase"] + p.get("slope", 0) / 2 * t * t
            part = cycles - np.floor(cycles)
            x += p["a"] * {
                "sine": lambda: np.sin(2 * np.pi * cycles),
                "square": lambda: np.where(part < 0.5, 1.0, -1.0),
                "triangle": lambda: 1 - 4 * np.abs(part - 0.5),
            }[p["kind"]]()
    if s["clip"]:
        x = np.clip(x, -s["clip"], s["clip"])
    if s["step"]:
        x = np.floor(x / s["step"] + 0.5) * s["step"]
    ticks = 1_000_000 + np.floor(t * TICKS + 0.5).astype(np.int64)
    if s["jitter"]:
        ticks += np.floor((uniform(77, len(t)) - 0.5) * s["jitter"] * TICKS / s["rate"]).astype(np.int64)
    keep = np.ones(len(t), bool)
    for first, count in s["missing"]:
        keep[first:first + count] = False
    return x[keep], ticks[keep]


# ---- Textbook definitions. ----

def window(kind, n):
    """The periodic form. The numbers are those of Harris (1978) and of the usual 5-term flat top."""
    terms = {
        "Hann": [0.5, 0.5],
        "BlackmanHarris": [0.35875, 0.48829, 0.14128, 0.01168],
        "FlatTop": [0.21557895, 0.41663158, 0.277263158, 0.083578947, 0.006947368],
        "Rectangular": [1.0],
    }[kind]
    angle = 2 * np.pi * np.arange(n) / n
    return sum((-1) ** m * c * np.cos(m * angle) for m, c in enumerate(terms))


def spectrum(x, kind):
    """The mean square in each bin (one-sided, corrected for the window), and the mean value."""
    w = window(kind, len(x))
    dc = np.average(x, weights=w)
    power = np.abs(np.fft.rfft((x - dc) * w)) ** 2 / w.sum() ** 2
    power[1:-1] *= 2
    return power, dc


def noise_bandwidth(kind, n):
    w = window(kind, n)
    return n * np.sum(w**2) / np.sum(w) ** 2


def fourier(wave, harmonic, points=2_000_000):
    """The height of one harmonic of a wave with period 1: the Fourier integral, by the midpoint rule."""
    t = (np.arange(points) + 0.5) / points
    y = wave(t)
    return 2 * abs(np.mean(y * np.exp(-2j * np.pi * harmonic * t)))


def wave_rms(wave, points=2_000_000):
    y = wave((np.arange(points) + 0.5) / points)
    return math.sqrt(np.mean(y**2) - np.mean(y) ** 2)


def crossings(x, on, off):
    """The places where the signal comes to the `on` side after it was on the `off` side."""
    side = np.where(on(x), 1, np.where(off(x), -1, 0))
    places = np.flatnonzero(side)
    sides = side[places]
    return places, sides


def check(what, expected, limit, why, at=0):
    return dict(what=what, at=int(at), expected=float(expected), limit=float(limit), why=why)


# ---- The runs. ----

EXACT = "same samples and same definition: only the rounding of the two programs"
OUTPUT = {}


def spectra():
    runs = []

    def run(name, sig, checks, kind="Hann", length=4096, averaging="None", frames=1, hop=0, samples=0):
        runs.append(dict(name=name, signal=sig, window=kind, length=length, averaging=averaging,
                         frames=frames, hop=hop or length, samples=samples or length, checks=checks))

    # The whole transform, bin by bin, against numpy.fft.
    SIGNALS["wide"] = signal(65536, sine(1, 123.4), sine(0.001, 333.3), noise(0.05, 1), dc=-0.7)
    x, _ = make("wide")

    def exact(power, dc, kind, length, rate=1000.0, ac_power=None):
        top = math.sqrt(power.max())
        ac_power = power[1:].sum() if ac_power is None else ac_power
        places = [1, 2, length // 8, int(np.argmax(power)), length // 2 - 1, length // 2]
        return [check("bin", math.sqrt(power[k]), 1e-9 * top, EXACT, at=k) for k in places] + [
            check("acRms", math.sqrt(ac_power / noise_bandwidth(kind, length)), 1e-9, EXACT),
            check("dc", dc, 1e-9, EXACT),
            check("binWidth", rate / length, 1e-12, EXACT)]

    for kind in ["Hann", "BlackmanHarris", "FlatTop", "Rectangular"]:
        run("transform", "wide", exact(*spectrum(x[:4096], kind), kind, 4096), kind)
    for length in [256, 512, 1024, 2048, 8192, 16384, 32768, 65536]:
        run("transform", "wide", exact(*spectrum(x[:length], "Hann"), "Hann", length), length=length)

    # Averages of more than one frame. Frames of 1024 that move by 256, and "4 frames" of memory.
    length, hop, memory = 1024, 256, 4
    stacks = [spectrum(x[s:s + length], "Hann") for s in range(0, 16 * length, hop)]
    # docs/signal-lab.md: exponential, on power. Until the memory is full it is the plain mean by time.
    power, dc = stacks[0][0].copy(), stacks[0][1]
    for i, (p, d) in enumerate(stacks[1:], start=2):
        share = hop / min(length + (i - 1) * hop, memory * length)
        power, dc = (1 - share) * power + share * p, (1 - share) * dc + share * d
    run("average", "wide", exact(power, dc, "Hann", length), length=length, averaging="Average", frames=memory, hop=hop, samples=17 * length - hop)
    held = np.max([p for p, _ in stacks], axis=0)
    # No signal has the highest values of all the frames at one time, so the RMS value is that of the newest frame.
    run("peak hold", "wide", exact(held, stacks[-1][1], "Hann", length, ac_power=stacks[-1][0][1:].sum()), length=length, averaging="PeakHold", hop=hop, samples=17 * length - hop)

    # From here on the reference is the signal itself, not a second transform.
    lab = "docs/signal-lab.md: Hann finds a sine to 0.05 bin and 1 %"
    bin4 = 1000 / 4096

    def tone(index, f, a, amplitude=0.01, bins=0.05, why=lab, width=bin4):
        return [check("peakHz", f, bins * width, why, index), check("peakAmplitude", a, amplitude * a, why, index)]

    SIGNALS["1 V + 1 mV"] = signal(4096, sine(1, 100.07), sine(0.001, 130.19, 0.7), dc=0.25)
    small = "docs N4: 0.5 dB"
    run("two tones", "1 V + 1 mV", [check("peaks", 2, 0, "two sines")] + tone(0, 100.07, 1)
        + tone(1, 130.19, 0.001, amplitude=10 ** (0.5 / 20) - 1, why=small)
        + [check("peakDb", 20 * math.log10(0.001 / math.sqrt(2)), 0.5, small, 1),
           check("dc", 0.25, 0.0025, lab), check("acRms", math.sqrt((1 + 1e-6) / 2), 0.01 * math.sqrt(0.5), lab)], "BlackmanHarris")

    sin = lambda t: np.sin(2 * np.pi * t)
    alias = "the harmonics above half of the rate come back as small errors: 1 % for the 97th one"
    for name, wave in {
        "clipped sine": lambda t: np.clip(2 * sin(t), -1.5, 1.5),
        "square": lambda t: np.where(t < 0.5, 1.0, -1.0),
        "triangle": lambda t: 1 - 4 * np.abs(t - 0.5),
    }.items():
        f = 10.37
        SIGNALS[name] = signal(4096, sine(2, f) if name == "clipped sine" else shape(name, 1, f),
                               clip=1.5 if name == "clipped sine" else 0)
        run("harmonics", name, sum([tone(i, h * f, fourier(wave, h), amplitude=0.01, why=lab) for i, h in enumerate((1, 3))], [])
            + [check("acRms", wave_rms(wave), 0.01 * wave_rms(wave), alias), check("dc", 0, 0.01, alias)])

    # A converter adds an error of step / sqrt(12): Bennett (1948).
    for bits, step in [(12, LSB12), (16, LSB16)]:
        name = f"{bits}-bit sine"
        SIGNALS[name] = signal(4096, sine(1, 60.03), dc=1.2, step=step)
        run("converter", name, tone(0, 60.03, 1, amplitude=0.001, bins=0.005, why="0.1 %: a step is far smaller")
            + [check("dc", 1.2, step, "one step"), check("acRms", math.sqrt(0.5 + step**2 / 12), step, "one step")])

    SIGNALS["1e6 V + 1 mV"] = signal(4096, sine(0.001, 50.05), dc=1e6)
    run("large offset", "1e6 V + 1 mV", [check("peaks", 1, 0, "one sine")] + tone(0, 50.05, 0.001)
        + [check("dc", 1e6, 1e-5, "1 % of the sine"), check("acRms", 0.001 / math.sqrt(2), 1e-5, "1 %")])
    SIGNALS["1 nV sine"] = signal(4096, sine(1e-9, 50.05))
    run("tiny", "1 nV sine", [check("peaks", 1, 0, "one sine")] + tone(0, 50.05, 1e-9)
        + [check("acRms", 1e-9 / math.sqrt(2), 1e-11, "1 %")])

    for name, value in [("constant 3.3 V", 3.3), ("zero", 0.0), ("constant 1e6 V", 1e6)]:
        SIGNALS[name] = signal(4096, dc=value)
        run("no signal", name, [check("peaks", 0, 0, "a constant has no sine"), check("dc", value, 1e-12 * abs(value), "rounding"),
                                check("acRms", 0, 1e-12 * abs(value), "rounding")])

    # One sample that is wrong. Its energy is A^2 / N, times what the window is at its place.
    n, at = 4096, 2048
    SIGNALS["one spike"] = signal(n, spike(1, at), dc=2)
    x, _ = make("one spike")
    w = window("Hann", n)
    run("one spike", "one spike", [
        check("acRms", math.sqrt(np.sum((w * (x - np.average(x, weights=w))) ** 2) / np.sum(w**2)), 1e-9, "Parseval: the same sum in the time"),
        check("peaks", 0, 0, "a pulse has all frequencies and no sine")])
    SIGNALS["one spike at the start"] = signal(n, spike(1, 0), dc=2)
    run("one spike", "one spike at the start", [check("acRms", 0, 1e-6, "the Hann window is 0 at the first sample: a limit")])

    SIGNALS["white noise"] = signal(1024 * 200, noise(0.5, 7), dc=1)
    for kind in ["Hann", "BlackmanHarris", "FlatTop", "Rectangular"]:
        # docs N5 has 3 % of the power for half of the band.
        run("noise, 200 frames", "white noise", [
            check("acRms", 0.5, 0.0075, "docs N5: 3 % of the power, which is 1.5 % of the RMS value"),
            check("dc", 1, 4 * 0.5 / math.sqrt(1024 * 200 / noise_bandwidth(kind, 1024)), "4 standard errors of a mean"),
            check("peaks", 0, 0, "noise has no sine")], kind, 1024, "Average", 200, samples=1024 * 200)

    # Slow signals: less than about 3 cycles have no answer, and the app must say so.
    slow = "docs, 'Signals that are too slow for the frame'"
    for cycles, states in [(0.7, 1), (1.5, 1), (3.0, 0)]:
        name = f"{cycles:g} cycles"
        SIGNALS[name] = signal(4096, sine(1, cycles * 1000 / 1024, 0.25), dc=1.2)
        checks = [check("isTooSlow", states, 0, slow), check("lowestHz", 3 * 1000 / 1024, 1e-9, slow)]
        if not states:
            checks += tone(0, cycles * 1000 / 1024, 1, amplitude=0.001, bins=0.005, why="the remark of WindowFunction.LowestBin", width=1000 / 1024)
        run("slow", name, checks, length=1024)
        if states:
            run("slow, longer frame", name, tone(0, cycles * 1000 / 1024, 1), length=4096)
    OUTPUT["spectra"] = runs


def purity():
    """The harmonics of the largest sine, and the noise."""
    runs = []
    rate, length, f = 1000.0, 4096, 50.07

    def run(name, sig, checks, kind="BlackmanHarris", length=length, averaging="None", frames=1):
        runs.append(dict(name=name, signal=sig, window=kind, length=length, averaging=averaging, frames=frames,
                         hop=length, samples=length * frames, checks=checks))

    def fit(x, f, orders):
        """IEEE 1057, the fit of a sine with a known frequency: the least squares of a sine, its harmonics and a constant.
        What the fit leaves is the noise. This has no window and no Fourier transform."""
        t = np.arange(len(x)) / rate
        columns = [np.ones(len(x))] + [g(2 * np.pi * h * f * t) for h in orders for g in (np.cos, np.sin)]
        a = np.stack(columns, axis=1)
        c = np.linalg.lstsq(a, x, rcond=None)[0]
        heights = np.hypot(c[1::2], c[2::2])
        noise = math.sqrt(np.sum((x - a @ c) ** 2) / (len(x) - a.shape[1]))
        return heights, noise

    made = "the harmonics that the signal was made with: 1 %, as for the height of a sine"
    fitted = "IEEE 1057 fit of the same samples: 0.5 dB, 3 standard errors of the noise in a frame"
    heights = {2: 0.01, 3: 0.003, 5: 0.001}
    SIGNALS["known harmonics"] = signal(length, sine(1, f), *[sine(a, h * f, 0.1 * h) for h, a in heights.items()], noise(0.0005, 11), dc=0.5)
    x, _ = make("known harmonics")
    found, rest = fit(x, f, [1, 2, 3, 5])
    thd = math.sqrt(sum(a * a for a in heights.values()))
    for kind in ["BlackmanHarris", "Hann", "FlatTop"]:
        run("known harmonics", "known harmonics", [
            check("thd", thd, 0.01 * thd, made), check("snr", 20 * math.log10(found[0] / math.sqrt(2) / rest), 0.5, fitted),
            check("harmonic", 0.01, 0.0001, made, 2), check("harmonic", 0.003, 0.00006, made + ", and the noise", 3),
            check("isFound", 1, 0, "it is 30 dB above the noise in one bin", 5), check("isFound", 0, 0, "there is none", 4),
            check("sinad", 20 * math.log10(found[0] / math.sqrt(2) / math.hypot(rest, thd / math.sqrt(2))), 0.1, made)], kind)

    # Bennett (1948): a converter of N bits has 6.02 N + 1.76 dB for a sine of the full height. This one is smaller.
    for bits, step in [(12, LSB12), (16, LSB16)]:
        name = f"{bits}-bit sine"
        run("converter", name, [check("snr", 20 * math.log10(math.sqrt(0.5) / (step / math.sqrt(12))), 0.5,
                                      "Bennett: a step has the noise of step / sqrt(12)")])

    # 3, 5, 7 and 9 are the harmonics to the tenth one. The others are "noise" by the definition.
    square = lambda t: np.where(t < 0.5, 1.0, -1.0)
    first = fourier(square, 1) / math.sqrt(2)
    odd = math.sqrt(sum(fourier(square, h) ** 2 / 2 for h in (3, 5, 7, 9)))
    whole = math.sqrt(wave_rms(square) ** 2 - first**2)
    run("square wave", "square", [
        check("thd", odd / first, 0.01 * odd / first, "Fourier integral: 0.43 with the harmonics to the ninth"),
        check("sinad", 20 * math.log10(first / whole), 0.1, "all that is not the first harmonic: 0.483"),
        check("isFound", 0, 0, "a square wave has no even harmonic", 2)], "BlackmanHarris")

    # No harmonic: the app can only say what the largest one could be.
    SIGNALS["sine and noise"] = signal(length * 16, sine(1, f), noise(0.01, 12))
    x, _ = make("sine and noise")
    for frames, averaging in [(1, "None"), (16, "Average")]:
        heights1, rest = fit(x[:length * frames], f, [1])
        run(f"no harmonic, {frames} frame(s)", "sine and noise", [
            check("found", 0, 0, "there is none"),
            check("snr", 20 * math.log10(heights1[0] / math.sqrt(2) / rest), 0.5, fitted)], averaging=averaging, frames=frames)
    # Near the noise, the noise in the bins of the harmonic is 12 % of its power. 64 frames make the error small.
    SIGNALS["harmonic near the noise"] = signal(length * 64, sine(1, f), sine(0.01, 2 * f), noise(0.05, 16))
    run("near the noise, 64 frames", "harmonic near the noise", [
        check("found", 1, 0, "only the second one"), check("harmonic", 0.01, 0.0003, "3 %, of which the noise would take 6 %", 2)],
        "Hann", averaging="Average", frames=64)
    SIGNALS["noise only"] = signal(length, noise(0.5, 13))
    run("no sine", "noise only", [check("hasHarmonics", 0, 0, "there is no sine to compare with")])
    SIGNALS["slow sine"] = signal(length, sine(1, 1.1), noise(0.001, 14))
    run("too slow", "slow sine", [check("hasHarmonics", 0, 0, "the harmonics lie over each other")])
    OUTPUT["purity"] = runs


def sweeps():
    """The worst error of a sine of 1 V at any place between the bins and at any phase."""
    runs = []
    n = 1024
    good = "the remark of WindowFunction.LowestBin: 0.005 bin and 0.1 %"
    for kind, lowest in [("Hann", 3), ("BlackmanHarris", 4), ("FlatTop", 5), ("Rectangular", 3)]:
        for name, first, last, distance in [("in the middle", 100, 101, 100), ("near 0 Hz", 0.3, lowest + 4, lowest - 0.5),
                                            ("near half of the rate", n / 2 - lowest - 4, n / 2 - 0.3, lowest - 0.5)]:
            # With no window, the lobe of the mirror image is 1 / (2 pi b) high, b bins from the mirror. It decides
            # which neighbour of the highest bin is the higher one while the sine is nearer than 1 / (2 b) to the
            # centre of that bin. On the wrong side the error is two times that.
            limits = (0.005, 0.001, good) if kind != "Rectangular" else (1 / distance, 0.02, "no window: 1 / (distance to the mirror) bins, and 2 %")
            runs.append(dict(name=name, window=kind, length=n, first=first, last=last, lowest=lowest, steps=80, phases=16, checks=[
                check("bins", 0, limits[0], limits[2]), check("amplitude", 0, limits[1], limits[2]),
                check("acRms", 0, 0.01 if kind != "Rectangular" else 0.1, "docs N3, as for the amplitude"),
                check("peaks", 1, 0, "a clean sine has one peak"),
                # The side lobes are 92 dB down. The app takes them from the peak that it sees, and a sine that is
                # too slow or too fast can be larger than that.
                check("falsePeak", 0, 1e-4, "80 dB below the sine")]))
    OUTPUT["sweeps"] = runs


def recorded():
    """
    The method of Welch: the mean power of frames that overlap by a half. The samples after the last frame of a part get
    one more frame, which ends with them. Its weight is that of its new samples.
    """
    runs = []

    def run(name, sig, checks, kind="Hann", length=1024, hold=False):
        runs.append(dict(name=name, signal=sig, window=kind, length=length, hold=hold, checks=checks))

    def welch(x, parts, length, kind="Hann", hold=False):
        frames, weights = [], []
        for a, b in parts:
            starts = list(range(a, b - length + 1, length // 2))
            rest = b - (starts[-1] + length)
            frames += [spectrum(x[s:s + length], kind) for s in starts]
            weights += [1.0] * len(starts)
            if rest > 0:
                frames.append(spectrum(x[b - length:b], kind))
                weights.append(rest / (length / 2))
        powers = np.array([p for p, _ in frames])
        mean = np.average(powers, axis=0, weights=weights)
        ac = math.sqrt(mean[1:].sum() / noise_bandwidth(kind, length))
        return (powers.max(0) if hold else mean), np.average([d for _, d in frames], weights=weights), ac, len(frames)

    def exact(power, dc, ac, frames, length):
        top = math.sqrt(power.max())
        return [check("frames", frames, 0, "counted")] + [
            check("bin", math.sqrt(power[k]), 1e-9 * top, EXACT, k) for k in (1, 55, int(np.argmax(power)), length // 2)] + [
            check("dc", dc, 1e-9, EXACT), check("acRms", ac, 1e-9, EXACT)]

    SIGNALS["recording"] = signal(10_000, sine(1, 77.7), noise(0.1, 3), dc=0.4)
    x, _ = make("recording")
    for hold in (False, True):
        run("mean of frames" if not hold else "highest of frames", "recording", exact(*welch(x, [(0, len(x))], 1024, hold=hold), 1024), hold=hold)

    # Samples are missing at two places. No frame may go across them.
    SIGNALS["recording with gaps"] = signal(10_000, sine(1, 77.7), noise(0.1, 3), dc=0.4, missing=[(3000, 1), (5000, 700)])
    x, _ = make("recording with gaps")
    run("gaps", "recording with gaps", exact(*welch(x, [(0, 3000), (3000, 4999), (4999, len(x))], 1024), 1024)
        + [check("peakHz", 77.7, 0.05 * 1000 / 1024, "docs N3"), check("peakAmplitude", 1, 0.01, "docs N3")])

    # 6000 samples at 1 kHz and then 4000 at 500 Hz: only the first part can be in one spectrum.
    SIGNALS["two rates"] = signal(6000, sine(1, 77.7), rate=1000.0, then=(4000, 500.0))
    run("two rates", "two rates", [
        check("rate", 1000, 1e-6, "most samples have this rate"),
        check("otherRates", 4000, 1, "counted; the sample at the change can be in either part"),
        check("peakHz", 77.7, 0.05 * 1000 / 1024, "docs N3"), check("peakAmplitude", 1, 0.01, "docs N3")])
    OUTPUT["recorded"] = runs


def over_time():
    """The spectrum over time: 256 rows for the frequency, and in each cell the highest power of its frames and bins."""
    runs = []
    rows, length, columns = 256, 512, 100

    # A tone that goes from 50 Hz to 250 Hz in 100 s, with 5 s that are missing.
    SIGNALS["chirp"] = signal(100_000, sine(1, 50, slope=2), noise(0.001, 15), missing=[[60_000, 5000]])
    x, ticks = make("chirp")
    # The edges of the columns are at round device times, so the clock must start where ReferenceTests.FirstTick is.
    ticks += (datetime(2026, 12, 24) - datetime(1, 1, 1)).days * 24 * 3600 * TICKS - 1_000_000
    width = (ticks[-1] - ticks[0]) // (columns - 1) + 1
    cells = {}
    hop = min(length // 2, int(width / TICKS * 1000))
    for first, end in [(0, 60_000), (60_000, 95_000)]:
        for start in range(first, end - length + 1, hop):
            power, _ = spectrum(x[start:start + length], "Hann")
            column = ticks[start + length // 2] // width
            row = np.minimum(np.arange(len(power)) * rows // (len(power) - 1), rows - 1)
            best = np.zeros(rows)
            np.maximum.at(best, row, power)
            cells[column] = np.maximum(cells.get(column, 0), best)
    last = ticks[-1] // width
    checks = []
    for at in [2, 30, 58, 70, 97]:
        column = last - columns + 1 + at
        hz = 50 + 2 * ((column + 0.5) * width - ticks[0]) / TICKS
        checks.append(check("ridge", hz, 1000 / 2 / rows + 2 * width / TICKS / 2, "the frequency of the tone then: a row, and half of what it moves in a column", at))
        for row in [1, int(np.argmax(cells[column])), 200, rows - 1]:
            checks.append(check("cell", 10 * math.log10(cells[column][row]), 1e-4, EXACT + ", kept with 7 digits", at * rows + row))
    checks.append(check("empty", 1, 0, "the samples are missing", 63))
    checks.append(check("empty", 0, 0, "there are samples", 58))
    runs.append(dict(name="tone that rises", signal="chirp", window="Hann", length=length, columns=columns, checks=checks))

    # The user chose a range. The frames are from SciPy, so this also compares two programs that were not written together.
    for name, low, high, is_log, length in [("60 to 130 Hz", 60, 130, False, 4096), ("20 to 400 Hz, logarithmic", 20, 400, True, 2048)]:
        cells = {}
        hop = min(length // 2, int(width / TICKS * 1000))
        for first, end in [(0, 60_000), (60_000, 95_000)]:
            hz, _, power = scipy.signal.spectrogram(
                x[first:end], 1000.0, scipy.signal.get_window("hann", length), noverlap=length - hop, detrend="constant", scaling="spectrum", mode="psd")
            edges = (np.geomspace if is_log else np.linspace)(low, high, rows + 1)
            for n in range(power.shape[1]):
                column = ticks[first + n * hop + length // 2] // width
                best = np.zeros(rows)
                for row in range(rows):
                    inside = (hz >= edges[row]) & (hz < edges[row + 1])
                    middle = (np.sqrt(edges[row] * edges[row + 1]) if is_log else (edges[row] + edges[row + 1]) / 2)
                    best[row] = power[inside, n].max() if inside.any() else power[np.argmin(np.abs(hz - middle)), n]
                cells[column] = np.maximum(cells.get(column, 0), best)
        checks = []
        for at in [8, 20, 35, 70, 90]:
            column = last - columns + 1 + at
            top = int(np.argmax(cells[column]))
            for row in {3, max(4, top), 200, rows - 1}:
                checks.append(check("cell", 10 * math.log10(cells[column][row]), 1e-4, "scipy.signal.spectrogram, kept with 7 digits", at * rows + row))
            hz = 50 + 2 * ((column + 0.5) * width - ticks[0]) / TICKS
            if low < hz < high:
                checks.append(check("ridge", hz, edges[top + 1] - edges[top] + 2 * width / TICKS / 2,
                                    "the frequency of the tone then: a row, and half of what it moves in a column", at))
        runs.append(dict(name=name, signal="chirp", window="Hann", length=length, columns=columns, fromHz=low, toHz=high, isLog=is_log, checks=checks))
    OUTPUT["overTime"] = runs


def bands():
    """The RMS value in bands of frequencies. The numbers that the signal was made with come first, then SciPy."""
    runs = []
    rate = 1000.0

    def run(name, sig, kind, checks, own=()):
        runs.append(dict(name=name, signal=sig, kind=kind, own=[list(b) for b in own], checks=checks))

    def places(per_octave, count=200):
        """IEC 61260-1, base 10: the middles are 1000 * G^(x / b), and a band reaches G^(1 / 2b) to each side, with G = 10^0.3."""
        g = 10 ** 0.3
        return [(1000 * g ** ((2 * x - 1) / (2 * per_octave)), 1000 * g ** ((2 * x + 1) / (2 * per_octave))) for x in range(-count, count)]

    def measurable(per_octave, longest):
        return [(a, b) for a, b in places(per_octave) if b <= rate / 2 and max(8 / (b - a), 3 / a) * rate <= longest]

    def index(found, hz):
        return next(i for i, (a, b) in enumerate(found) if a <= hz < b)

    def inside(f, edges, width):
        """The share of each bin that is in the band: a bin is as wide as the space to the next one."""
        a, b = edges
        return np.clip((np.minimum(f + width / 2, b) - np.maximum(f - width / 2, a)) / width, 0, 1)

    def leak(bins):
        """How high the Hann window is, at the most, farther than this from a tone: the RMS value of all those bins together."""
        n = 4096
        w = window("Hann", n)
        worst = 0
        for offset in np.arange(0, 1, 0.1):
            power = np.abs(np.fft.fft(w * np.exp(2j * np.pi * (1000 + offset) * np.arange(n) / n)) / w.sum()) ** 2
            away = np.arange(n) - 1000 - offset
            worst = max(worst, power[(away > bins - 0.5) & (away < n / 4)].sum() / noise_bandwidth("Hann", n))
        return math.sqrt(worst)

    # Tones in the middle of their bands. What is in each band is known, and nothing is in the others.
    tones = [(2, 1.0), (16, 0.2), (31.6, 0.05), (125.9, 0.5), (251.2, 0.01)]
    SIGNALS["tones in bands"] = signal(300_000, *[sine(a, f, 0.1 * i) for i, (f, a) in enumerate(tones)], dc=1.5)
    for per_octave, kind in [(3, "ThirdOctave"), (1, "Octave")]:
        found = measurable(per_octave, 65536)
        level = [math.sqrt(sum(a * a / 2 for f, a in tones if low <= f < high)) for low, high in found]
        checks = [check("count", len(found), 0, "counted, from the definition of the places")]
        checks += [check("from", a, 1e-9 * a, "IEC 61260-1, base 10", i) for i, (a, _) in enumerate(found)]
        checks += [check("to", b, 1e-9 * b, "IEC 61260-1, base 10", i) for i, (_, b) in enumerate(found)]
        for f, _ in tones:
            i = index(found, f)
            checks.append(check("rms", level[i], 0.001 * level[i], "the tones that the signal was made with: 0.1 %", i))
            checks.append(check("highest", level[i], 0.002 * level[i], "a steady tone has the same level in each frame: 0.2 %", i))
        for i in range(len(found)):
            if level[i] == 0:
                # A band has 8 bins or more, which tells how many bins a tone is away from its nearer end.
                bins = [8 / (found[i][1] - found[i][0]) * max(found[i][0] - f, f - found[i][1]) for f, _ in tones]
                limit = math.sqrt(sum(a * a / 2 * leak(d) ** 2 for d, (_, a) in zip(bins, tones)))
                checks.append(check("rms", 0, limit, "nothing is there: only the side lobes of the Hann window from the tones in other bands", i))
        checks.append(check("acRms", math.sqrt(sum(a * a / 2 for _, a in tones)), 1e-5, "the sum of the tones"))
        run(f"tones, {kind}", "tones in bands", kind, checks)

    # Noise. One transform of the whole signal gives the power that is in a band, with no window and no frames (Parseval).
    count = 65536 * 8
    SIGNALS["noise in bands"] = signal(count, noise(1, 21), sine(0.5, 200.3))
    x, _ = make("noise in bands")
    whole = np.abs(np.fft.rfft(x)) ** 2 / count**2
    whole[1:-1] *= 2
    f = np.arange(len(whole)) * rate / count
    found = measurable(3, 65536)
    checks = []
    for i, (a, b) in enumerate(found):
        level = math.sqrt(whole[(f >= a) & (f < b)].sum())
        # The window gives less weight to some samples. The two are estimates from B T values: 4 standard errors of their RMS values.
        doubt = 4 * level / (2 * math.sqrt((b - a) * count / rate))
        checks.append(check("rms", level, doubt, "numpy.fft of the whole signal: 4 standard errors for the noise in this band", i))
    # A chain of filters, as in an instrument. Its ends are not sharp, and for noise that is as much outside as inside.
    for i, (a, b) in enumerate(found):
        if a < 20:
            continue
        sos = scipy.signal.butter(8, [a, b], "bandpass", fs=rate, output="sos")
        level = math.sqrt(np.mean(scipy.signal.sosfilt(sos, x)[20_000:] ** 2))
        checks.append(check("rms", level, 0.02 * level + 4 * level / (2 * math.sqrt((b - a) * count / rate)),
                            "scipy.signal.butter of order 8: 2 % for its ends, and 4 standard errors", i))
    run("noise, third-octaves", "noise in bands", "ThirdOctave", checks)

    # The bands of a user, in frames of the same length, against scipy.signal.welch. No band of these needs more than 1024 samples.
    own = [(10, 40), (100, 200.3), (150.5, 260.25), (100, 500)]
    lengths = [1024, 256, 256, 256]
    checks = [check("count", 4, 0, "all of them")]
    for i, ((a, b), length) in enumerate(zip(own, lengths)):
        hz, density = scipy.signal.welch(x, rate, "hann", length, detrend=False)
        density[-1] *= 1 if b >= rate / 2 else 0
        share = inside(hz, (a, b), rate / length)
        if b >= rate / 2:
            share[-1] = 1
        checks.append(check("rms", math.sqrt((density * share).sum() * rate / length), 1e-6, "scipy.signal.welch: the same frames", i))
    run("bands of a user", "noise in bands", "Own", checks, own)
    OUTPUT["bands"] = runs


def peaks_over_time():
    """Tones that move. `at` is the time in seconds. The numbers that the signal was made with come first, then SciPy."""
    runs = []
    rate, length = 1000.0, 1024
    # The strongest first, as the app has them.
    tones = [(1.0, 50.3, 0.0), (0.3, 120.0, 0.1), (0.1, 260.7, -0.05)]
    SIGNALS["tones that move"] = signal(300_000, *[sine(a, f, 0.1 * i, slope) for i, (a, f, slope) in enumerate(tones)], noise(0.02, 51), dc=0.8)
    x, _ = make("tones that move")
    bin_width = rate / length
    checks = [check("count", 3, 0, "three tones, and none in the noise")]
    for i, (a, f, slope) in enumerate(tones):
        checks.append(check(f"presence{i}", 1, 0, "the tone is there all the time"))
        for at in (10, 75, 150, 225, 290):
            checks.append(check(f"hz{i}", f + slope * at, 0.05 * bin_width, "the tone that the signal was made with: 0.05 bin", at))
            checks.append(check(f"rms{i}", a / math.sqrt(2), 0.02 * a / math.sqrt(2), "the tone that the signal was made with: 2 %, with this noise", at))
    runs.append(dict(name="tones that move", signal="tones that move", length=length, moments=400, checks=checks))

    # One frame for each moment, against the highest place of the same frame in a transform with 4000 points in 4 bins.
    checks = []
    w = window("Hann", length)
    for frame in (0, 123, 400, 583):
        start = frame * length // 2
        part = x[start:start + length]
        part = (part - np.average(part, weights=w)) * w
        for i, (a, f, slope) in enumerate(tones):
            near = f + slope * (start + length / 2) / rate
            edges = [near - 2 * bin_width, near + 2 * bin_width]
            fine = np.abs(scipy.signal.zoom_fft(part, edges, 4000, fs=rate, endpoint=True)) * math.sqrt(2) / w.sum()
            at = int(np.argmax(fine))
            why = "scipy.signal.zoom_fft of the same frame"
            checks.append(check(f"frameHz{i}", np.linspace(*edges, 4000)[at], 0.05 * bin_width, why + ": 0.05 bin, with this noise", frame))
            checks.append(check(f"frameRms{i}", fine[at], 0.01 * fine[at], why + ": 1 %, with this noise", frame))
    runs.append(dict(name="each frame", signal="tones that move", length=length, moments=100_000, checks=checks))
    OUTPUT["peaksOverTime"] = runs


def timings():
    runs = []

    def run(name, sig, count, rate, limit, why):
        SIGNALS.setdefault(name, sig)
        runs.append(dict(name=name, signal=name, checks=[check("count", count, 0, "counted"), check("rate", rate, limit, why)]))

    run("1 kHz", signal(4096), 4096, 1000, 1e-6, "exact to the clock")
    run("3518 Hz", signal(4096, rate=3518.0), 4096, 3518, 3518 / 4095 * 1e-7 * 3518, "the clock has steps of 100 ns: one step in the whole frame")
    run("30 % jitter", signal(4096, sine(1, 50.05), jitter=0.3), 4096, 1000, 1000 * 0.3 / 4095, "both ends can be off by half of the jitter")
    run("one sample missing", signal(4096, missing=[(1000, 1)]), 3095, 1000, 1e-6, "exact to the clock")
    run("a gap of 50", signal(4096, missing=[(4000, 50)]), 46, 1000, 1e-6, "exact to the clock")
    run("0.5 Hz", signal(300, rate=0.5), 300, 0.5, 1e-9, "exact to the clock")
    OUTPUT["timings"] = runs


def statistics():
    """Mean, deviation (n - 1), RMS, minimum, maximum: from the definitions, with exact sums (math.fsum)."""
    runs = []
    SIGNALS["one sample"] = signal(1, dc=3.3)
    SIGNALS["two samples"] = signal(2, spike(1, 1), dc=3.3)
    SIGNALS["12-bit noise"] = signal(20_000, noise(0.004, 11), dc=1.2, step=LSB12)
    SIGNALS["16-bit noise"] = signal(20_000, noise(0.002, 12), dc=-3.3, step=LSB16)
    for name in ["clipped sine", "square", "triangle", "1 V + 1 mV", "12-bit sine", "16-bit sine", "white noise", "constant 3.3 V", "zero",
                 "constant 1e6 V", "one spike", "1e6 V + 1 mV", "1 nV sine", "0.7 cycles", "one sample", "two samples", "12-bit noise", "16-bit noise"]:
        x, _ = make(name)
        n = len(x)
        mean = math.fsum(x) / n
        squares = math.fsum((x - mean) ** 2) - math.fsum(x - mean) ** 2 / n
        deviation = math.sqrt(max(0, squares) / (n - 1)) if n > 1 else 0
        size = max(abs(x.min()), abs(x.max()))
        # A double has 16 digits: what is left of a small part next to a large one is 1e-16 of the large one.
        limit = 1e-12 * np.ptp(x) + 4e-16 * size
        runs.append(dict(name=name, signal=name, checks=[
            check("count", n, 0, "counted"), check("mean", mean, limit, EXACT), check("deviation", deviation, limit, EXACT),
            check("rms", math.sqrt(math.fsum(x * x) / n), limit + 1e-15 * size, EXACT),
            # The sine and the logarithm of two math libraries differ in the last digits.
            check("minimum", x.min(), 1e-14 * size, EXACT), check("maximum", x.max(), 1e-14 * size, EXACT),
            check("peakToPeak", np.ptp(x), 2e-14 * size, EXACT)]))
    OUTPUT["statistics"] = runs


def nice(x):
    """The next number up of 1, 2, 5, 10, 20, 50 ..."""
    decade = 10.0 ** math.floor(math.log10(x))
    return next(f * decade for f in (1, 2, 5, 10) if x <= f * decade * (1 + 1e-9))


def histograms():
    """The counts of numpy.histogram. The bins are those that docs/signal-lab.md describes: as many as the rule
    of Rice asks for, a round number wide, or a whole number of converter steps with each step inside a bin."""
    runs = []
    for name, step in [("white noise", 0), ("12-bit noise", LSB12), ("16-bit noise", LSB16), ("clipped sine", 0), ("1e6 V + 1 mV", 0)]:
        x, _ = make(name)
        wanted = np.ptp(x) / min(max(2 * len(x) ** (1 / 3), 12), 120)
        if step:
            width = step * math.ceil(wanted / step)
            low = x.min() - step / 2
        else:
            width = nice(wanted)
            low = math.floor(x.min() / width) * width
        edges = low + width * np.arange(math.floor((x.max() - low) / width) + 2)
        counts, _ = np.histogram(x, edges)
        runs.append(dict(name=name, signal=name, step=step, width=width, low=low, counts=counts.tolist()))
    OUTPUT["histograms"] = runs


def cycles():
    """The frequency from the edges of 1000 samples, at 16 phases: the worst error."""
    runs = []

    def run(name, kind, f, limit, why, known="yes", rms=0.0, phases=16):
        runs.append(dict(name=name, kind=kind, f=f, noise=rms, count=1000, rate=1000.0, phases=phases, known=known, checks=[check("hz", f, limit, why)]))

    # A straight line between two samples misses the middle of a sine by at most this part of an interval
    # (0.0074 at 6 samples in a cycle). Both ends of the time can have it.
    def bound(f):
        w = 2 * math.pi * f / 1000
        u = np.linspace(0, 1, 1001)
        a, b = np.sin(-w * u), np.sin(w * (1 - u))
        miss = np.max(np.abs(-a / (b - a) - u))
        return f * 2 * miss / max(1000 - 2 * 1000 / f, 1000 / f) + 1e-9

    line = "a straight line between two samples, at both ends"
    run("sine, not two cycles", "sine", 1.7, bound(1.7), line, known="maybe")
    for f in [3.1, 10.37, 50.05, 123.4567, 250.3]:
        run("sine", "sine", f, bound(f), line)
    run("sine, near a third of the rate", "sine", 320.7, 2 * 320.7 / 1000, "1 sample at both ends")
    for f in [360.3, 450.3, 499.9]:
        run("sine, near half of the rate", "sine", f, 0, "fewer than three samples in a cycle: no answer", known="no")
    # At some phases of these, each second or third cycle has no sample past the hysteresis, and it is always the same one.
    for f in [375, 400, 3000 / 7]:
        run("sine, a simple part of the rate", "sine", f, 0, "fewer than three samples in a cycle: no answer", known="no", phases=40)
    run("square", "square", 10.37, 10.37 * 1 / (1000 - 2000 / 10.37), "an edge is between two samples: half an interval at each end")
    run("less than one cycle", "sine", 0.6, 0, "no two edges: no answer", known="no")
    run("noisy sine", "sine", 10.37, 10.37 * 2 * (4 * 0.05 / (2 * math.pi * 10.37 / 1000)) / (1000 - 2000 / 10.37), "4 deviations of the noise on the slope, at both ends", rms=0.05)
    run("noisy sine, 8 samples in a cycle", "sine", 123.4567, bound(123.4567) + 123.4567 * 2 * (4 * 0.05 / (2 * math.pi * 123.4567 / 1000)) / (1000 - 2000 / 123.4567), "the line, and 4 deviations of the noise on the slope, at both ends", rms=0.05)
    OUTPUT["cycles"] = runs


def triggers():
    """A direct search for the samples that fire, and the number of times past a limit."""
    fires, alarms = [], []
    SIGNALS["noisy sine"] = signal(20_000, sine(1, 3.3), noise(0.1, 21), dc=0.5)
    SIGNALS["12-bit slow sine"] = signal(20_000, sine(0.05, 0.7), noise(0.001, 22), step=LSB12)
    SIGNALS["pulses"] = signal(5000, shape("square", 1, 7.3), spike(5, 1234), spike(5, 1236), spike(5, 4999))
    for name, level, hysteresis in [("noisy sine", 0.5, 0.4), ("noisy sine", 1.3, 0.0), ("12-bit slow sine", 0.0, 0.0),
                                    ("12-bit slow sine", 16 * LSB12, 2 * LSB12), ("pulses", 3.0, 0.5), ("pulses", 0.0, 0.1)]:
        x, _ = make(name)
        for sign, edge, side in [(1, "Rising", "Above"), (-1, "Falling", "Below")]:
            y, l = sign * x, sign * level
            places, sides = crossings(y, lambda v: v >= l, lambda v: (v < l) & (v - l <= -hysteresis))
            found = places[1:][(sides[1:] == 1) & (sides[:-1] == -1)]
            fires.append(dict(name=f"{edge}, {name}", signal=name, kind=edge, level=level, hysteresis=hysteresis, count=len(found),
                              sum=int(found.sum()), first=found[:5].tolist()))
            places, sides = crossings(y, lambda v: v > l, lambda v: v - l <= -hysteresis)
            starts = (sides == 1) & np.r_[True, sides[:-1] == -1]
            past = x[y > l]
            alarms.append(dict(name=f"{side}, {name}", signal=name, kind=side, level=level, hysteresis=hysteresis, count=int(starts.sum()),
                               extreme=float(sign * np.max(sign * past)) if len(past) else None))
    OUTPUT["triggers"] = fires
    OUTPUT["alarms"] = alarms


def limits():
    """The times past a limit in a recording, found one part at a time: a gap ends what goes on."""
    runs = []
    SIGNALS["noisy sine with gaps"] = signal(20_000, sine(1, 3.3), noise(0.1, 23), missing=[(4000, 700), (4705, 1000), (12_000, 30)])
    for name, level, hysteresis in [("noisy sine with gaps", 0.5, 0.4), ("noisy sine with gaps", -0.9, 0.0),
                                    ("12-bit slow sine", 16 * LSB12, 2 * LSB12), ("pulses", 3.0, 0.5), ("pulses", 0.0, 0.1)]:
        x, ticks = make(name)
        for sign, side in [(1, "Above"), (-1, "Below")]:
            events = []
            for part in np.split(np.arange(len(x)), np.flatnonzero(np.diff(ticks) > 20 * TICKS / 1000) + 1):
                past, back = part[sign * (x[part] - level) > 0], part[sign * (x[part] - level) <= -hysteresis]
                at = part[0]
                while len(past[past >= at]):
                    start = past[past >= at][0]
                    # Without a hysteresis, a value at the level is not past it, and ends the time.
                    ends = back[back > start]
                    end = ends[0] if len(ends) else part[-1]
                    events.append([int(ticks[start]), int(ticks[end]), float(sign * np.max(sign * x[start:end + 1])), len(ends) == 0])
                    if not len(ends):
                        break
                    at = end
            runs.append(dict(name=f"{side}, {name}, {level:.3g}", signal=name, kind=side, level=level, hysteresis=hysteresis, count=len(events),
                             total=sum(e[1] - e[0] for e in events), longest=max((e[1] - e[0] for e in events), default=0),
                             farthest=sign * max(sign * e[2] for e in events) if events else None,
                             events=[dict(zip(["fromTicks", "toTicks", "extreme", "isOpen"], e)) for e in events[:4] + events[4:][-4:]]))
    OUTPUT["limits"] = runs


def cursors():
    runs = []
    SIGNALS["cursor signal"] = signal(3000, sine(1, 4.7), noise(0.05, 31), dc=0.3, missing=[(1200, 300)])
    x, ticks = make("cursor signal")
    t = (ticks - 1_000_000) / TICKS
    for a, b in [(0.1003, 0.9004), (0.9004, 0.1003), (1.0, 2.2), (0.5, 0.5), (2.9, 2.9991)]:
        inside = x[(t >= min(a, b)) & (t <= max(a, b))]
        va, vb = x[np.argmin(np.abs(t - a))], x[np.argmin(np.abs(t - b))]
        runs.append(dict(name=f"{a:g} s to {b:g} s", signal="cursor signal", a=a, b=b, checks=[
            check("a", va, 1e-12, EXACT), check("b", vb, 1e-12, EXACT), check("delta", vb - va, 1e-12, EXACT),
            check("mean", inside.mean(), 1e-12, EXACT), check("rms", math.sqrt(np.mean(inside**2)), 1e-12, EXACT),
            check("peakToPeak", np.ptp(inside), 1e-12, EXACT), check("count", len(inside), 0, "counted")]))
    OUTPUT["cursors"] = runs


def captures():
    """The place of zero is where the true signal meets the level."""
    runs = []
    for name, kind, f, a, dc, level in [("slow sine", "Rising", 2.3, 2.0, 1.0, 1.0), ("sine", "Rising", 50.05, 2.0, 1.0, 1.8),
                                       ("falling sine", "Falling", 50.05, 2.0, 1.0, 1.8), ("fast sine", "Rising", 123.4567, 1.0, 0.0, 0.0)]:
        key = f"capture: {name}"
        SIGNALS[key] = signal(3000, sine(a, f), dc=dc)
        x, _ = make(key)
        u = math.asin((level - dc) / a) / (2 * math.pi)
        u = u if kind == "Rising" else 0.5 - u
        # The error of a straight line is h^2 / 8 times the bend. Divided by the slope it is a time.
        w = 2 * math.pi * f
        reach = np.linspace(-1, 1, 201) / 1000
        bend = np.max(np.abs(a * w**2 * np.sin(2 * np.pi * u + w * reach)))
        slope = np.min(np.abs(a * w * np.cos(2 * np.pi * u + w * reach)))
        limit = bend / slope / 8 / 1000**2 + 1e-7
        runs.append(dict(name=name, signal=key, kind=kind, level=level, f=f, crossing=(u - 0.1) / f, limit=limit,
                         why="a straight line between two samples: interval^2 / 8 x bend / slope, and one step of the clock"))
    OUTPUT["captures"] = runs


def formulas():
    """The formulas of a math channel on arrays, against numpy. Values without a finite result are null."""
    n = 40
    a = np.round(gaussian(41, n) * 2, 6)
    b = np.round(gaussian(42, n) * 3 + 0.5, 6)
    a[0], b[0], a[1], b[1], a[2], b[2] = 0, 0, 1e6, 1e-9, -4, 2
    rows = {
        "AI0 - AI1": a - b,
        "sqrt(AI0^2 + AI1^2)": np.hypot(a, b),
        "(AI0 + AI1) / 2": (a + b) / 2,
        "AI0 * 1/3": a / 3,
        "1/3 * AI0": a / 3,
        "AI0 / AI1": np.divide(a, b, out=np.full(n, np.nan), where=b != 0),
        "-AI0^2": -(a**2),
        "AI1 - AI0^2": b - a**2,
        "AI0^3": a**3,
        "2^-AI0": np.exp2(-a),
        "AI0^0.5": np.sqrt(np.where(a >= 0, a, np.nan)),
        "Abs(AI0) * sin(2*pi*AI1)": np.abs(a) * np.sin(2 * np.pi * b),
        "Atan(AI0) + Tan(AI1)": np.arctan(a) + np.tan(b),
        "Exp(AI1) - 1": np.exp(b) - 1,
        "Ln(AI0)": np.log(np.where(a > 0, a, np.nan)),
        "20 * Log10(Abs(AI0))": 20 * np.log10(np.where(a != 0, np.abs(a), np.nan)),
        "Log(AI0, 2)": np.log2(np.where(a > 0, a, np.nan)),
        "Max(AI0, AI1) - Min(AI0, AI1)": np.maximum(a, b) - np.minimum(a, b),
        "AI0 % 0.3": np.fmod(a, 0.3),
        "Floor(AI0) + Ceiling(AI1)": np.floor(a) + np.ceil(b),
        "Round(AI0, 2)": np.round(a, 2),
        "if(AI0 > AI1, AI0, AI1)": np.maximum(a, b),
        "7 / 2 * AI0": 3.5 * a,
        "100000.0 * 100000 * AI0": 1e10 * a,
        "1e-3 * AI0": 1e-3 * a,
    }
    OUTPUT["formulas"] = dict(a=a.tolist(), b=b.tolist(), rows=[
        dict(text=k, values=[float(v) if np.isfinite(v) else None for v in values]) for k, values in rows.items()])


def main():
    with np.errstate(all="ignore"):
        for group in [spectra, purity, sweeps, recorded, over_time, bands, peaks_over_time, timings, statistics, histograms, cycles, triggers, limits, cursors, captures, formulas]:
            group()
    text = json.dumps(dict(signals=SIGNALS, **OUTPUT), indent=None, separators=(",", ":"), allow_nan=False)
    # One run on a line, so that a change shows in a diff.
    text = text.replace('{"name":', '\n{"name":').replace('],"', '],\n"')
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(text + "\n")
    print(f"{OUT}: {len(text) / 1024:.0f} kB")


if __name__ == "__main__":
    main()
