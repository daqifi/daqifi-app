# Parity-audit visual capture tooling

Renders the **original WPF app** (`daqifi-desktop`) and the **Avalonia port**
(desktop + Android mobile shell) to PNGs and builds side-by-side montages, so we
can compare the port against the original screen-by-screen and track UI-parity
gaps.

Used for the 2026-07-22 parity audit → issues **#5–#14**.

## What it captures

| Harness | App | How | Output |
|---|---|---|---|
| `AvaloniaCapture/` | the Avalonia port | boots the **real** app headless (Skia, no display) and drives the view-models | `<out>/avalonia/desktop-*.png`, `mobile-{portrait,landscape}-*.png`, `devicelogs-*.png`, `dialog-*.png` |
| `WpfCapture/` | the original WPF app | runs the **real** app off-screen, captures via `RenderTargetBitmap` | `<out>/wpf/wpf-*.png` |
| `montage.py` | — | pairs them left/right with labels | `<out>/montage/*.png` |

`coverage.py` in this directory is the **non**-visual half of the same question:
it diffs the two source trees rather than their pixels, at the symbol level by
default and at the *binding* level with `--bindings`. Nothing else here depends
on it; see its module docstring and `docs/parity-ledger.md`.

Both harnesses render **without a device connected** (empty states), driving the
UI by reflection — desktop tabs via `SelectedIndex` (0–4) and flyouts via the
VM booleans (`IsAppSettingsOpen`, `IsNotificationsOpen`,
`IsLiveGraphSettingsOpen`, `IsLogSummaryOpen`); the mobile shell is hosted in a
headless window at the Galaxy A16's true logical content size — portrait
(384×800) and landscape (820×360) — and navigated by raising `Click` on the named
nav buttons (`NavChannels`/`RailChannels`…); since #213 the **dialogs** are
constructed directly with their real view-models and seeded per state, see
[Dialogs](#dialogs); and since #280 the **Device Logs** pivot inside the Logged
Data pane is captured in each of its five states, four of which need a device —
still not a real one, see [Device Logs](#device-logs).
`DAQIFI_TEST_MODE=1` is set so no modal dialogs / firewall prompts appear and the
per-user data dir is used.

## Requirements

The two legs do **not** have the same requirements, and that is the whole shape of
this tool: `WpfCapture` boots the original WPF app and therefore needs Windows at
all, while `AvaloniaCapture` is RID-less and runs on whatever host you are sitting
at. So there are two supported host shapes.

**WSL — both legs, i.e. an actual parity comparison:**

- **Windows .NET 10 SDK** at `C:\Program Files\dotnet\dotnet.exe`. Both harnesses
  are driven with the *Windows* dotnet from WSL, because WPF requires Windows.
- The sibling repo **`daqifi-desktop`** checked out next to this one
  (`GitHub/daqifi-desktop`), for the WPF leg. If it lives elsewhere, edit the
  `ProjectReference` in `WpfCapture/WpfCapture.csproj`.
- **python3 + Pillow** in WSL for the montages (`pip install pillow`).

**macOS / Linux — the Avalonia leg only:**

- A .NET 10 SDK that satisfies the repo's `global.json` (pinned, `rollForward:
  disable`). `run.sh` uses `dotnet` from `PATH`; if that one cannot satisfy the
  pin, point it at one that can: `DOTNET=~/.dotnet/dotnet ./run.sh`.
- Nothing else. No Pillow, no sibling repo — the WPF leg and the montages are
  skipped, loudly, and the script says so rather than printing "Done" over a
  half-run comparison.

This is what closed #89: the harness used to pin `RuntimeIdentifier=win-x64`, so
the visual gate had **no macOS coverage at all**. It now has a macOS capture leg.
It still has no macOS-vs-WPF comparison, because there is no WPF anywhere but
Windows — see [Limitations](#limitations).

## Run

```bash
# from WSL, in this directory — both legs + montages
./run.sh                # writes to ./out (gitignored)
./run.sh /some/out/dir  # or a custom out dir

# from macOS/Linux — Avalonia leg only, into <out>/avalonia
DOTNET=~/.dotnet/dotnet ./run.sh /some/out/dir

# prove the capture is deterministic on this host BEFORE trusting any comparison
./run.sh --determinism /some/out/dir                       # 5 runs
DETERMINISM_RUNS=10 ./run.sh --determinism /some/out/dir    # more, if you are chasing a flake

# then: capture once and diff every screen against the committed baseline
./run.sh --check-baseline /some/out/dir

# or run that same comparison over captures you already have — which is what CI does
# with the determinism run's own first set, so the two checks share one capture
./run.sh --check-captured /some/out/dir/determinism/r1
```

**Go through `run.sh`, not a bare `dotnet run`.** It builds `-c Release`, and that is
load-bearing: a **Debug** capture cannot reproduce the committed baseline on any host at
any commit, because `MobileShellView` appends `AppVersion.ShortBuildMetadata` to the
version line under `#if DEBUG` and that metadata is the git commit SourceLink stamps into
`InformationalVersion`. The mobile stream screens then carry the short SHA of whatever
commit built them. It presents as a regression rather than as a mistake — a couple of
screens differ by a tenth of a percent of their pixels while every other screen is
byte-identical, and a Debug capture is self-consistent, so repeating it confirms the
difference instead of exposing it. The tell is that the differing pixels are a short hex
string beside the version number (found from the wrong end in #262).

`run.sh` also passes `-p:SourceRevisionId=capture`. Since #346 the settings drawer shows the
version with its short commit in every configuration, so a capture built from git would move
`desktop-6` and `desktop-min-6` at every commit. With the fixed value the row reads
`3.3.0 (capture)`. A bare `dotnet run` of the harness shows the real commit there, and those two
screens then differ from the baseline for that reason alone.

Every mode fails non-zero on anything it cannot vouch for, including an **incomplete**
capture. `AvaloniaCapture` declares the screens it is contracted to produce
(`ExpectedScreens`) and fails the run if any is absent or if it wrote one that is not on
the list — because several capture sites can decline to fire and only print `[SKIP]`, and
a screen dropped that way vanishes from every downstream comparison too. A determinism
run would then report a clean `17/17` and a baseline check would never look for the
missing name. A gate that quietly shrinks its own scope is worse than no gate.

### Always run `--determinism` on a host you have not captured from before

It captures the Avalonia side N times into `<out>/determinism/r1..rN` and requires
every PNG to be byte-identical to the first run's, failing non-zero if any differs,
is missing, or if there is nothing to compare at all.

Since #191 this is also a **CI gate**: the `Desktop head on macOS` job runs it on every
pull request, additionally asserts the size of the capture set independently of the
harness's own `ExpectedScreens` list (the workflow states the number itself), and uploads
`<out>/determinism/` as an artifact when it fails, so the differing PNGs are in hand.

Since #188 the **baseline is gated there too, over the same captures**: the job runs
`--determinism` first, and then points `--check-captured` at `determinism/r1` — one of
the sets every other run was just shown to byte-match. So a green macOS job says both
"this runner is stable" and "this runner reproduces the bytes recorded on a developer's
Mac", about one set of bytes, for the cost of the captures that had already happened.

The order is load-bearing rather than tidy. A baseline check on a host whose captures
race is a machine for manufacturing differences that are not regressions — which is
exactly why the baseline half stayed out of CI until #202 removed the last such race.

That artifact also carries each pass's `.capture-determinism-N.log`, copied in under
`capture-logs/` with the leading dot dropped. The job has to copy them because
`run_capture` writes them at the output *root*, one level above the directory being
uploaded, and as dotfiles — so nothing under the upload's `path:` matched them. Without
that copy the one failure with nothing else to go on, a pass that dies before writing a
single PNG, produced an artifact with no files in it at all.

This is not ceremony. Avalonia's animation clock advances with wall time, so whether
a fade-in has finished when the shutter opens is a race, and a racing harness
produces differences indistinguishable from a real regression: on this project two
runs of the *same binary at the same commit* once differed on **65.6%** of pixels,
which read as a catastrophic visual break and was a half-finished fade.
`AvaloniaCapture` refuses to save a frame it cannot prove is still (`SettledFrame`),
and the per-screen `settled in N round(s)` line reports how long that took.

**The first macOS run of this mode found two ways that settle loop could still lose
the race**, both fixed in the same change that unpinned the RID:

- Consecutive frames were compared with no time between them, so a transition sitting
  at 20% opacity produced two identical samples and the loop stopped there. One run in
  eight saved `mobile-portrait-3-storage` with **81% of its pixels** wrong — the whole
  pane at the wrong opacity, reported as `settled`. Fixed by spacing the samples
  (`SettleSampleInterval`).
- The three right-hand drawers are one `SplitView`, and the sweep opened the next one
  while the previous close was still animating. That left a one-pixel-wide flip on the
  pane edge, 50/50 per run.

Both are in `Program.cs` with the measurements attached. The lesson generalises: a
settle loop is only as good as the evidence that it settled, and "two samples agreed"
is not evidence unless something could have changed between them.

**The third one was not a settle problem at all** (#201), and it is why `Encode` no
longer calls `CaptureRenderedFrame`. That reads the headless *framebuffer* — one
persistent surface the compositor updates in place, a dirty region at a time — so what
came back depended on the sequence of partial redraws that built it, not only on what
the window looked like. A settle loop cannot see that: a picture assembled by one
sequence of redraws is exactly as *still* as the same picture assembled by another.
Concretely, with the `SplitView` pane open the column immediately left of it (x=1059,
the 1440-minus-380 edge) was covered by more than one redraw, and 8-bit quantisation
between passes left ±1 on the six pixels per screen where a content divider crosses it
— on three screens, always the same values, sub-perceptual, and enough to fail byte
identity **~1 capture run in 5 on `macos-latest`** while never failing in 40 on the
baseline Mac. Waiting longer made it worse, because more time means more redraws.

`Encode` now renders the window into a fresh `RenderTargetBitmap`, which starts blank
and is drawn once, so the bytes are a function of the visual tree and nothing else.
Switching left 15 of the 18 screens byte-identical; the three that moved are the
`SplitView` flyouts, by those 18 pixels, and their new hashes are the ones CI had been
intermittently producing all along. The settle loop stays — it fixes a tree that is
genuinely still moving, which this does nothing about.

**The fourth was a settle problem again**, and it is the reason `SettledFrame` now wants
**three** identical frames rather than two (#253). Spacing the samples makes "nothing
changed" evidence only while the thing that might be moving moves faster than a pixel per
interval — and an *eased* transition does not, at its end. The three right-hand drawers open
by animating the `SplitView` pane's width to `OpenPaneLength=380`, and the last 1% of that
ease crawls: one 50 ms gap can pass with every pixel rounding to the same value. Instrumented
immediately after the capture returned, the pane came back `340, 0, 380, 447` on most runs
and `344, 0, 376, 447` on others — settled, saved, and four pixels short of open, which
re-lays out every glyph inside the pane and moves **7,063** of its pixels. It flipped about
one run in three, on the minimum-size drawer screens that first ran into it; the full-size
ones have the same shape and have simply been landing past the end of the ease. Requiring the
agreement to hold across two intervals instead of one made it much rarer — and moved **no**
bytes: all 34 screens are identical to the pre-fix capture, so the rule removed a chance of
saving the wrong frame rather than changing which frame is right. It did not make it go away;
see the fifth.

**The fifth is the fourth again, and it is why `SettledFrame` now waits for a *fact*
rather than for stillness** (#278). Measured over **51 `--determinism` runs** on trees
carrying the three-sample rule, the pane still saved short in **five of them, 9.8%** —
`desktop-min-8` three times, `desktop-min-7` once, `desktop-min-9` once, every full-size twin
zero. 720 − `OpenPaneLength=380` = **340** is the open pane's left edge in every good frame;
the bad ones sat at **341–342**, one to two pixels short, moving 1.1–2.0% of the image with a
worst channel delta of 222. Not noise, either: `desktop-min-8`'s wrong hash came back three
separate times across two trees.

The rate went **up** under host load — 2 of 39 idle, **3 of 12 (25%)** with two CPU spinners
running — and that is the argument against a fourth sample, and against the fifth after it. A
longer stillness window is meant to buy confidence that nothing moved; under CPU pressure what
gets delayed is the animation's own tick, so consecutive encodes match *because nothing was
scheduled between them*. Stillness gets cheaper to fake exactly when the host is busiest, and
no finite number of 50 ms samples bounds a scheduler stall. (Nor would it have been free — one
more required sample is 34 × 50 ms = **+1.7 s per run** — and separating a 10% rate from a 3%
one takes several hundred runs, so a constant bump could not have been validated at any
denominator worth spending.)

So for this one transition the harness stops inferring. `MainWindow.axaml` *declares* the end
state — one `SplitView`, `OpenPaneLength="380"` — which means there is a right answer to check
against, which is exactly what stillness lacks. `DesktopPaneAtRest` resolves that `SplitView`
and its `PART_PaneRoot` once per sweep, and `SettledFrame` accepts a frame only when it is
**still AND the pane is at the width the app declares** for its current open/closed state.
Strictly stronger than the rule it joins rather than a replacement for it, and it adds no
constant: the wait is bounded by the `SettleMaxRounds` budget that was already there, so a
stalled animation costs rounds instead of producing a baseline, and if the budget runs out the
run fails **by name** with both widths in the message.

Demonstrated on demand rather than waited for. With the render timer frozen once the pane
comes within four pixels of open — the measured failure mode written down as code — the
pre-fix harness reports `[OK] … settled in 4 round(s)` for whichever of `desktop-min-7/8/9`
the freeze caught and **saves** those frames: across two demo runs, three screens and then
two, differing from the committed baseline by **1.1–4.1%** of pixels with a worst channel
delta of **222** — the field signature. The same lever on the fixed harness fails every caught
screen by name — `it is 376 wide (Bounds=344, 0, 376, 447) but the pane is OPEN, and
MainWindow.axaml declares OpenPaneLength=380` — saves nothing, and exits non-zero.

Under two CPU spinners the natural flake reproduces too, and the before/after is the same
shape: `origin/main` `0bb55ec` lost a screen in **4 of 16** runs (all `desktop-min-7`; three of
the four wrong frames share one hash, so it is a repeatable attractor rather than noise),
against **0 of 16** on the fixed harness under the same lever. Idle, 30 runs on the fixed
harness were clean. Zero baseline bytes moved throughout.

**What that guard does not cover.** It is a guard for the one animated end state the app
declares. Every other screen still rests on the settle rule, which is the right tool when the
harness cannot know what the tree is supposed to settle *to*. The generalisation is
`EndState`: where a capture depends on a transition reaching a state the app names, read the
number back and wait for it, rather than waiting for the pixels to go quiet.

**The sixth is the fifth again, and it is why the harness now removes the pane's transition**
(#657). The guard above did its job: a stalled pane failed the run by name, and nothing was
saved. But the stall stayed, and a cheaper scene behind the drawer made it much more frequent
on a loaded host. #616 hid the empty Live Graph plot, and on one host at load 5 to 9 the
minimum-size drawers were refused in 4 of 8 runs, against 0 of 10 for `main` at load 5 to 7.
The transition is not the app's. Fluent's `SplitView` theme puts a `DoubleTransition` on
`PART_PaneRoot.Width` (200 ms to open, 100 ms to close). Its progress comes from the animation
clock, which `MediaContext` pulses only on a render pass that is not waiting for a composition
batch, so it depends on wall time and on host load.

`RemovePaneTransitions` sets an empty `Transitions` collection on `PART_PaneRoot` as a local
value, which outranks the theme's style setters. The pane then gets its width from one layout
pass, which is a plain dispatcher operation that `Pump` runs, with no clock or timer in the
path. Measured at idle on the baseline Mac, with a temporary probe on the first sample of each
capture: the pane is 380 wide on the first sample in 40 of 40 drawer captures (8 drawers, 5
`--determinism` runs), and every drawer settles in 2 rounds, the minimum. With the call
removed, the same probe finds the pane part of the way open in 40 of 40 (33 to 253 px, a
different width each run), and the drawers need 4 to 5 rounds. All 40 screens stay
byte-identical to the committed baseline, so the end state did not move. The end-state guard
stays as a backstop. A user still sees the slide: only the capture process changes.

**Why five runs and not two.** Both defects above were roughly coin-flips per run, and
two runs miss a 50/50 flip half the time; five gets that to ~6%, ten to ~0.2%, at about
15 s a run. portomatic's own `--determinism` captures twice — this is the same check at
the sample size the failures here actually call for.

The equivalent engine-side gate is `portomatic differential visual <a> <b>
--determinism` (portomatic #388), which also does the screen-by-screen comparison
against a candidate set. `--determinism` here is the dependency-free version of the
same check, for confirming a host before you feed captures to anything.

### Output paths under WSL (read this before hunting for missing PNGs)

Under WSL the harnesses are launched with the **Windows** dotnet, so they execute on
the Windows .NET runtime through interop and `Path.GetFullPath` resolves a
Linux-style argument against a Windows root:

| you pass | files actually land in | Linux sees them at |
|---|---|---|
| `/tmp/shots` | `C:\tmp\shots` | `/mnt/c/tmp/shots` |
| `C:\tmp\shots` | `C:\tmp\shots` | `/mnt/c/tmp/shots` |

This cost an hour once (#74): the tool reported 18 successful captures while
`ls /tmp/shots` showed an empty directory. `AvaloniaCapture` now prints the
**resolved** directory up front, flags the rewrite when it happens, and reports
the byte count of every file it writes — so that particular silent no-op is no
longer possible. Pass a Windows-style path when you want both sides to agree on
one location.

Note that `ls` hides dotfiles: the isolated `.appdata` directory (throwaway DB +
logs) is there even when a plain `ls` of the output dir suggests otherwise.

`run.sh` runs all three steps. To run a single harness directly:

```bash
# WSL
DOTNET="/mnt/c/Program Files/dotnet/dotnet.exe"
"$DOTNET" run --project AvaloniaCapture/AvaloniaCapture.csproj -c Release -- "C:\\path\\to\\out\\avalonia"
"$DOTNET" run --project WpfCapture/WpfCapture.csproj      -c Release -- "C:\\path\\to\\out\\wpf"
python3 montage.py /mnt/c/path/to/out

# macOS / Linux
~/.dotnet/dotnet run --project AvaloniaCapture/AvaloniaCapture.csproj -c Release -- /path/to/out/avalonia
```

**Never pass `-r` to a build or restore of `AvaloniaCapture`.** An explicit-RID
restore rewrites its `packages.lock.json` to that single RID and the next CI restore
fails `NU1004`; `Directory.Build.props` documents this at length. The project is
RID-less on purpose and resolves each host's native assets through `deps.json` at run
time.

## Dialogs

Every `Window` the app shows through `IDialogService` used to be **outside the visual gate
entirely** — the harness rendered the desktop panes, the drawers and the mobile shell, and
constructed no dialog at all (#213). That mattered more here than it would elsewhere,
because **XAML in this repo is not compile-checked**: the views carry no `x:DataType`, so
bindings resolve by reflection at run time. A green build cannot tell you whether a new
`TextBlock` renders, whether its binding resolves, or whether a `StaticResource` brush
exists. Three changes in a row (#209, #218, #219) therefore shipped with an explicit
"I did not render this dialog" disclosure.

`CaptureDialogs()` in `AvaloniaCapture/Program.cs` closes that. It runs **last**, after the
desktop and mobile phases, and captures one PNG per seeded state:

| screen | what it pins |
|---|---|
| `dialog-connect-wifi-scanning` | the empty state every open of the connect dialog starts in |
| `dialog-connect-usb-idle` | USB tab with one discovered device, no error |
| `dialog-connect-usb-error` | the same, plus `SerialConnectError` (#207/#209) |
| `dialog-connect-usb-nothing` | USB tab still scanning after a pass found nothing, with the help text (#1118) |
| `dialog-connect-manual-usb-error` | Manual USB tab with `ManualPortError` |
| `dialog-export-configure` | the export dialog's configuration form |
| `dialog-export-failed` | its result state with `ExportSucceeded` false |
| `dialog-firmware-uploading` | the bootloader dialog's upload scrim and its Cancel button (#241) |
| `dialog-firmware-close-refused` | the same dialog after `Close()` mid-upload: the window stays open and says why (#539) |

### Adding one

Append a `DialogScreen` to `DialogScreens()`, and add its name to `ExpectedScreens` — the
two lists are checked against each other in both directions, so forgetting either fails the
run rather than silently shrinking the gate. Then re-record the baseline (below) and bump
`expected=` in the macOS determinism step of `.github/workflows/build.yml`, which states the
screen count independently on purpose.

```csharp
yield return new DialogScreen
{
    Name = "dialog-something-state",
    Size = (560, 500),                       // the size the window's own AXAML declares
    Build = () => new SomeDialog { DataContext = SeededViewModel() },
    Prepare = w => SelectTab(w, "dialog-something-state", "USB"),   // needs a realized tree
    Inspect = w => RequireRenderedText(w, "dialog-something-state", "SomeAutomationId", Text),
};
```

Four rules, each of which cost someone real time:

- **Never start discovery.** See [Side effects](#side-effects-both-harnesses-boot-the-real-app).
  Seed the bound collection directly, with fixed literal values — anything a real finder,
  the clock or the environment produced would land in the PNG and the baseline would then be
  per-machine.
- **An indeterminate `ProgressBar` never settles**, so a dialog containing a visible one
  fails `SettledFrame` after all 40 rounds with a message that says nothing about progress
  bars. The connect dialog puts one behind a "Scanning…" overlay on three of its five tabs,
  so this is the *default* state of the dialog most likely to be captured next.
  `SettleIndeterminateProgress` now fails loudly and **by name** instead, and offers two
  remedies: **preferred**, seed the state that hides the overlay (a device in the list) —
  nothing is faked, that is a state the app really has; or
  set `FreezeIndeterminateProgress` when the scanning state *is* the subject, which stops
  the animation and logs that it did, because a frozen bar renders as its empty track rather
  than as the moving indicator a user sees. The settle rule itself is never loosened for
  everything: CI has caught a real six-pixel race with it (#201).
- **Assert the element, not just the picture.** A `TextBlock` whose binding silently failed
  to resolve and one that rendered an empty string are indistinguishable in a screenshot,
  and with no `x:DataType` the first is exactly what a renamed view-model member produces.
  `RequireRenderedText` reads it back out of the visual tree by
  `AutomationProperties.AutomationId` and prints type, visibility, bounds, foreground brush
  and text, separately from the pixels.
- **Select tabs by header, not by index** (`SelectTab`). An index is silently wrong the
  moment a tab is inserted before it, and the wrong tab saved under the right filename
  passes every check this tool has while being a picture of something else.

### Not covered: the autosizing alert family

`ErrorDialog`, `SuccessDialog`, `DuplicateDeviceDialog` and `MessageDialog` are
`SizeToContent`, and they are **deliberately absent**, because headless does not size them
the way a real window does. Measured: `DuplicateDeviceDialog` declares
`MinWidth="480" MinHeight="280"`, and headless its `Bounds`, `ClientSize`, `DesiredSize` and
`Width`/`Height` all come back **460×248** — under its own stated minimum. Nothing in the
headless windowing stack applies a window's min/max the way a platform window does, so a
capture at that size would be a picture of a dialog no user has, and pinning an arbitrary
size instead would photograph a layout the app never produces. Every screen this harness
takes is at a size the harness itself set, and that stays true. Covering this family needs
either a headless window that honours the constraints or a decision about what the "real"
size is; it is not a matter of adding another `DialogScreen`.

`FirmwareDialog` is absent for a different reason: `FirmwareDialogViewModel`'s constructor
starts a network fetch (`LoadFirmwareOptionsAsync`) that populates a bound `ComboBox`
asynchronously, so its rendered state is a race against github.com. Capturing it needs an
injected stub `IFirmwareDownloadService`, which makes the picture a picture of a stub.

## Device Logs

The Logged Data pane has two tabs, and until #280 the manifest only ever saw the first one.
`desktop-2-loggeddata` photographs the pane as it opens — on **APP LOGS** — and nothing
switched away, so `DeviceLogsView.axaml` and the **five** empty states it carries were
outside the gate entirely: `NO FILES`, `NO DEVICE CONNECTED`, `NO SD CARD`, `DEVICE BUSY`,
`SD CARD ERROR`. `mobile-{portrait,landscape}-3-storage` are not cover for it either — those
render `Views/Mobile/DeviceLogsMobileView.axaml`, a different file with its own markup.

That gap had already been used. #276 moved three of the five onto the shared
`emptyTitle`/`emptyBody` classes, and for **these three** the move was larger than for the
five desktop panes it re-recorded alongside them: those panes' sentences were already 15px
capped at 420, while Device Logs' were 13px capped at **320**, so the conversion reflowed
them rather than only recolouring them. #276's body says so and says it verified them by
hand through a capture site that was then reverted — so the check happened once and the repo
kept none of it.

`CaptureDeviceLogs()` in `AvaloniaCapture/Program.cs` closes that. It runs after the desktop
and mobile phases and before the dialogs, selects the pane, checks the `DeviceLogsTab` pivot
by `AutomationProperties.AutomationId`, and captures one PNG per state:

| screen | what it pins |
|---|---|
| `devicelogs-1-no-device` | the state a capture run is already in — nothing connected |
| `devicelogs-2-no-files` | connected, card OK, nothing logged to it |
| `devicelogs-3-no-sd-card` | `SdCardNotPresentException` through the app's classifier |
| `devicelogs-4-device-busy` | `SdOperationBlockedException` — the neutral panel from #146 |
| `devicelogs-5-sd-card-error` | the classifier's default arm, i.e. the red panel |

Four rules, of the same kind the dialog phase runs under:

- **One size, not two.** These are captured at `DesktopSize` only. Folding them into
  `SweepDesktop` would have run them at the minimum size too and added **ten** screens for
  one pane; this is a separate phase, the way the dialogs are. What that does not cover is
  these five at 720x480 — the pane is the same vertically-centred empty-state layout the
  `desktop-min-*` sweep already exercises on four sibling panes, and adding the second size
  later is five more names in `ExpectedScreens`.
- **Never connect anything.** Four of the five are behind
  `DeviceLogsViewModel.CanAccessSdCard`, which wants a selected device reporting
  `IsConnected`. `AbstractStreamingDevice.IsConnected` reads through to a live Core device
  and that property is `virtual`, so `PosedSerialDevice` overrides **only** it and is
  otherwise the app's own `SerialStreamingDevice` — seeded with the same fixed literals the
  dialog scenarios use, so nothing in the PNG can vary by host. Order matters: the device is
  selected while it still reads *disconnected* and only then flipped, because selecting an
  already-connected device runs `OnSelectedDeviceChanged`'s refresh branch and fires a real
  SD listing at it.
- **Pose through the app's own classifier, not through three string literals.**
  `SdCardFailureClassifier.Classify` is what picks the state, the terse status message and
  the guidance sentence in production, so routing the last three screens through it means
  they photograph the app's copy — and a change to that copy moves a hash. The one literal
  is the device-reported detail line on the error panel, which by definition is not the
  app's to own.
- **Assert the element, not just the picture** — and here that matters most at the
  *recording*, not at later runs. The five panels occupy one `Grid` cell and differ only in
  which is visible, so a state that failed to pose renders as an empty pane; with no
  `x:DataType` in this view, a renamed view-model member produces exactly that, silently. A
  picture of an empty pane recorded as a baseline is then the gate's idea of correct.
  `RequireRenderedText` reads each title back by `AutomationId` — the five
  `DeviceLogs*Title` ids exist for this — and fails by name if it is absent, invisible or
  reads something else.

## Window size, and the theme the whole manifest assumes

Two things every hash here silently depended on until #253, both of which the harness now
states out loud.

### The minimum window size (`desktop-min-*`)

The desktop sweep runs **twice**: once at 1440x900, and once at the window's own declared
minimum. `CaptureDesktop` reads that minimum off `MainWindow` (`MainWindow.axaml`:
`MinWidth="720" MinHeight="480"`) rather than restating it, so changing the AXAML
re-renders these screens and the baseline check reports it, instead of the two quietly
disagreeing. A window that declares no minimum arrives as `0x0` and fails the run — a
capture at a size the app does not name would gate nothing but the harness's own opinion,
which is also why there is no third, invented size.

The minimum is where clipping and overlap happen, and it had never been rendered: a green
visual gate meant "1440x900 did not change". It is a desktop-only sweep, because it is the
desktop `Window` that carries the constraint — the mobile shell is already captured at the
Galaxy A16's true logical size, and each dialog at the size its own AXAML declares.

Worth knowing before reading a `desktop-min-*` diff: the flyouts are one `SplitView` with a
fixed `OpenPaneLength="380"`, so at 720 wide the pane covers 380 of the window and the
pane's own content does **not** reflow with width. Measured when these were recorded, the
pane region of `desktop-min-6` and `desktop-min-8` was pixel-identical to the 1440-wide
capture's; `-7` and `-9` differed, because their empty states are vertically centred and
the window is 480 tall rather than 900. All nine are captured anyway — "the desktop set, at
both sizes" is a rule that needs no per-screen re-derivation and stays right when a flyout
later grows content that does reflow, which a curated subset would not.

### The theme pin (no light-theme screens, and why)

Every screen in this manifest is a **Dark** rendering. That is a property of the app, not of
the harness: `App.axaml` pins `RequestedThemeVariant="Dark"`, `DesignTokens.axaml` ships
`Dark` and `Default` carrying identical dark values and **no `Light` dictionary**, and no
view-model, view or setting exposes a theme switch. There is no light theme to gate.

The harness can nonetheless *render* one — it is one property assignment, and #253 measured
what comes back. With the pin removed the app follows the host, and this headless platform
reports **Light**: the resulting capture is byte-identical to one with `ThemeVariant.Light`
forced, and **10 of the 25 screens then in the manifest changed** — `desktop-8`,
`desktop-9`, `dialog-connect-wifi-scanning`, `dialog-export-configure`,
`dialog-firmware-uploading`, and all five mobile Stream/Storage/Settings screens. Those are
the surfaces built from Fluent's stock control chrome rather than from `DesignTokens.axaml`
brushes, and Fluent's chrome is the half of the app that *has* a light variant. The app's
own tokens do not, so what comes out is a hybrid — light controls on dark panels — that no
user can reach while the pin holds.

So there are no light baselines, and adding them would be worse than adding nothing:
it would freeze an unreachable hybrid as "correct" and double the gate's flake surface for
it. What the harness does instead is `RequireThemePinnedDark()`, which fails the run if
`RequestedThemeVariant` or `ActualThemeVariant` is anything but `Dark` and prints the host's
own variant beside them for context. That catches the one edit that makes the hybrid
reachable — deleting an attribute from `App.axaml`, which breaks no build and fails no other
test — for zero screens and zero run time. If the app ever grows a real light variant, that
assert is what to replace with light captures, and the ten screens above are the ones that
will move.

## Accessible names and tab selection (#630)

The harness also checks the desktop app the way VoiceOver reads it. Neither check writes a
pixel, and both run after the frame of the screen is saved, so no baseline moves because of
them.

1. **Accessible names.** After each of `desktop-1` to `desktop-9` is captured, the harness walks
   the visual tree of the window. It reads the runtime name of each visible interactive control
   (button, toggle, switch, tab, list row, slider, combo box, text box) from that control's own
   automation peer. The run fails on a control with no name, and on a name with no letter in
   it (the notifications button was named "0", the text of its badge). The minimum-size
   screens show the same controls, so they are not checked again.
2. **Tab selection.** After the five tab captures at the full size, the harness invokes the
   automation peer of each main tab, from the last to the first, and requires that the tab
   opens. On macOS the press action of VoiceOver (VO-Space) becomes an invoke. A plain
   `TabItem` peer is not an invoke provider, so the press did nothing (Avalonia 12.1.6,
   `accessibilityPerformPress` in `native/Avalonia.Native/src/OSX/automation.mm`). The main
   tabs are `InvokableTabItem`s for this reason.

The capture runs without a device, so the checks see only the controls of the empty app.
`Daqifi.Avalonia.Tests/Views/DesktopAutomationNameTests.cs` applies the same naming rule to the
markup, which also covers the controls that appear only with data (channel tiles, session rows,
device tiles).

## Baselines

`baselines/<os>-<arch>.sha256` records the SHA-256 of every Avalonia screen the harness
produces, for one host — a dated reference point for "has anything moved". The count is
deliberately not restated here: it is `ExpectedScreens` in `AvaloniaCapture/Program.cs`,
and the workflow's own `expected=` in `.github/workflows/build.yml`, which are the two
places that are checked against reality on every run. `./run.sh --check-baseline`
captures once and verifies against the one for the current host, failing on a changed
screen, a missing one, and one the baseline does not list (`shasum -c` only checks the
names it was given, so the extra-file direction is checked separately).

`desktop-6-settings-drawer`, `desktop-min-6-settings-drawer`, `mobile-portrait-1-stream` and
`mobile-portrait-5-settings` were re-recorded 2026-12-27 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for
the version change from 4.0.2 to 4.1.0. They read `4.1.0 (capture)`, and the phone stream screen `v4.1.0`. A
pixel diff against a capture of `main` at `19f07bb3` changes only the box around that text. Three local
`--determinism` runs agreed on all forty-one screens. The other thirty-seven hashes are `main`'s.

`dialog-export-configure` and `dialog-export-failed` were re-recorded 2026-12-24 (macOS 26.5, Apple
silicon, .NET SDK 10.0.303) for the export as a web page. The form of one session has a new group, File
type, so the dialog is 480 high in place of 390. Three local `--determinism` runs agreed on all forty-one
screens, and the hashes are from run 1. The other thirty-nine hashes are `main`'s.

The ten screens that show the Live Graph (`desktop-1-livegraph`, `desktop-6-settings-drawer`,
`desktop-7-notifications-flyout`, `desktop-8-livegraph-settings-flyout`, `desktop-9-summary-flyout` and the
same five `desktop-min-*`) were re-recorded 2026-12-23 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for
the signal lab. The toolbar of the graph has a button for the spectrum. Three local `--determinism`
runs agreed on all forty-one screens, and the hashes are from run 1. The other thirty-one hashes are `main`'s.

The ten screens that show the Live Graph (`desktop-1-livegraph`, `desktop-6-settings-drawer`,
`desktop-7-notifications-flyout`, `desktop-8-livegraph-settings-flyout`, `desktop-9-summary-flyout` and the
same five `desktop-min-*`) were re-recorded 2026-12-23 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for
the cursors of the signal lab. The toolbar has a button with a ruler, which is grey while the graph is empty. Three local `--determinism`
runs agreed on all forty-one screens, and the hashes are from run 1. The other thirty-one hashes are `main`'s.

`devicelogs-5-sd-card-error` was re-recorded 2026-12-22 (macOS 26.5, Apple silicon, .NET SDK 10.0.303)
for #1439. The panel says "An unexpected error occurred. Details: …" in place of only the text of the
exception. Three local `--determinism` runs agreed on all forty-one screens, and the hash is from run 1.
The other forty hashes are `main`'s.

`devicelogs-3-no-sd-card` was re-recorded 2026-12-22 (macOS 26.5, Apple silicon, .NET SDK 10.0.303)
for #1439. The panel says "Insert a FAT32 card", not "FAT32-formatted": the app speaks of a format only
with the warning that it erases all recordings. Three local `--determinism` runs agreed on all forty-one
screens, and the hash is from run 1. The other forty hashes are `main`'s.

`mobile-portrait-1-stream`, `mobile-landscape-1-stream` and `mobile-portrait-5-settings` were
re-recorded 2026-12-21 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for #1270. The capture has no
device that connected before, so the Live Graph card now shows the three first-use steps in place of
NO DEVICE CONNECTED. In landscape the card is a second column. The settings screen shows the portrait
Live Graph behind its drawer. Three local `--determinism` runs of the branch (merged with `main` at
`cf7a123a`) agreed on all forty-one screens, and the hashes are from run 1. The other thirty-eight
hashes are `main`'s.

The nine mobile screens (`mobile-portrait-1-stream` to `mobile-portrait-5-settings` and
`mobile-landscape-1-stream` to `mobile-landscape-4-profiles`) were re-recorded 2026-12-20 (macOS
26.5, Apple silicon, .NET SDK 10.0.303) for #1217. Every phone tab now shows one shared empty state
(`Views/Mobile/MobileEmptyState`): a round badge with a grey icon, a CAPS title and one body
sentence. Live Graph says NO DEVICE CONNECTED with no device, on a card of the page colour. The
Logged Data icon is grey, not white. Channels has a Scan for devices button in place of its hint
line. In landscape the scan button has 12 px above it. The settings screen shows the portrait Live
Graph behind its drawer. The Channels and Device Logs button shows SCAN FOR DEVICES (the pill
theme of #1216). The other thirty-two hashes are `main`'s. Three local `--determinism` runs of
the branch (merged with `main` at `438b9233`, after #1226 and #1241) agreed on all forty-one, and
the hashes are from run 1.

`desktop-9-summary-flyout` and `desktop-min-9-summary-flyout` were re-recorded 2026-12-20 (macOS,
Apple silicon, .NET SDK 10.0.303) for #1226. The Log Summary setting reads `Refresh Every (messages)`,
not `Refresh Every (msgs)`. The hashes were captured on the tree merged with `main` at `0c568e16`
(with #1215 and #1216). Three local `--determinism` runs agreed on all forty-one screens, and the hashes are
from run 1. The other thirty-nine hashes matched `main`'s manifest.

Seventeen screens were re-recorded 2026-12-20 (macOS, Apple silicon, .NET SDK 10.0.303) for #1216,
on the tree merged with #1215 below: every button and section label is now in capitals.
`desktop-8/9` and `desktop-min-8/9` (Plot Settings rows, Log Summary RESET), the five
`dialog-connect-*` screens (the dialog's own `AccentPillButton` now shows CONNECT), the four
`dialog-export-*` and `dialog-firmware-*` screens, and `mobile-portrait/landscape-1-stream` and
`-3-storage`. Three local `--determinism` runs agreed on all forty-one screens; the hashes are from
run 1. Before the merge, the PR's own CI `--determinism` artifact (five runs) gave the same set of
changed screens against the pre-#1215 manifest. The other twenty-four hashes did not move, which
shows that the desktop panes whose labels were already in capitals draw exactly as before.

Thirty-seven screens were re-recorded 2026-12-20 (macOS, Apple silicon, .NET SDK 10.0.303) for
#1215. The TextTertiary token is `#888C94` now (it was `#5A5E66`), so every empty-state title, hint
and description line is brighter. Every label on an Accent fill is the dark OnAccent token now, not
white: the AccentPillButton copies, the phone's scan and stream buttons and the debug console header.
The four screens that did not move are `dialog-export-configure`, `dialog-export-failed`,
`dialog-firmware-close-refused` and `dialog-firmware-uploading`. Three `--determinism` runs agreed on
all forty-one screens; the hashes are from run 1. Before the change, a capture of `main` matched the
committed manifest on all forty-one. An open PR that re-records any other screen must capture it
again after it merges with this change, because the two hashes do not compose.

`desktop-2-loggeddata` and `desktop-min-2-loggeddata` were re-recorded 2026-12-18 (macOS, Apple
silicon, .NET SDK 10.0.303) for #1195. The status-bar import button reads `IMPORT FILE`, not
`IMPORT SD LOG`, because it also imports a CSV export of this app. The empty state ends `or import an
SD card log or a CSV export.` The hashes are from run 1 of the PR's own CI `--determinism` artifact,
where all five runs agreed on all forty screens, and a local capture gave the same two hashes. The
other thirty-eight hashes did not move.

Twenty-three screens were re-recorded 2026-12-17 (macOS 26.5, Apple silicon, .NET SDK
10.0.303) for #1121: all eighteen `desktop-*` screens and the five `devicelogs-*` screens. The
top bar has no DEBUG toggle now, so it reads SETTINGS, HELP and the bell. Debug mode is the
DEVELOPER TOOLS switch in a new ADVANCED section at the bottom of the Settings drawer, which
the two `desktop-*-6-settings-drawer` screens show. Three `--determinism` runs agreed on all
forty screens. The hashes are from run 1. They were captured again after the merge of
`main` at `a29e4b83` (with #1119, whose own note is below), and again after the merge of
`main` at `37ae50ad` (with #1154, whose own note is below), each time on the merged tree: the
same twenty-three moved, and the other seventeen matched `main`'s manifest. An open PR that
re-records a `devicelogs-*` or `desktop-*` screen must capture that screen again after it
merges with this change, because the two hashes do not compose.

`desktop-9-summary-flyout` and `desktop-min-9-summary-flyout` were re-recorded 2026-12-17 (macOS
26.5, Apple silicon, .NET SDK 10.0.303) for #1154. With Status off, the Log Summary empty state now
reads SUMMARY STOPPED and says to turn on Status, and the "Log Session" row is gone. The other
thirty-eight hashes did not move. Three local `--determinism` runs agreed on all forty, and the
hashes are from run 1. PR #1135 also re-records these two screens; whichever PR merges second must
capture them again on the merged tree.

`devicelogs-2-no-files` to `devicelogs-5-sd-card-error` were re-recorded 2026-12-17 (macOS 26.5,
Apple silicon, .NET SDK 10.0.303) for #1119. DEVICE BUSY and SD CARD ERROR now use the round badge,
title and body of the other states. The status line names each fact once: `USB connected · SD card
OK · 0 files`, and `USB connected · SD card error` without the detail, which the error panel shows.
The busy panel's STOP STREAMING button shows only while the app runs a stream, so the capture, which
runs none, does not show it. The other thirty-six hashes did not move. Three local `--determinism`
runs agreed on all forty, and the hashes are from run 1.

`dialog-firmware-uploading` and `dialog-firmware-close-refused` were re-recorded 2026-12-17
(macOS 26.5, Apple silicon, .NET SDK 10.0.303) for #1122. The upload overlay is now the
opaque `Surface`, so the form no longer shows through it, and the text reads `Installing
firmware. This can take a few minutes.` and `42%`. Three `--determinism` runs agreed on all
forty screens. The hashes are from run 1. The other thirty-eight hashes were
unchanged from `a29e4b83`.

`dialog-connect-usb-nothing` was recorded 2026-12-17 (macOS 26.5, Apple silicon, .NET SDK
10.0.303) for #1118. Three `--determinism` runs agreed on all forty-one screens. The hash is
from run 1. The other forty hashes were unchanged from `a06e4388`. After the merge of `main` at
`a29e4b83` (with #1126), and again after the merge of `main` at `62744fd6` (with #1130,
#1135, #1156, #1157 and #1169), three `--determinism` runs agreed on all forty-one screens,
every hash matched the manifest, and this hash did not move.

The two mobile Logged Data screens, both desktop Logged Data sizes and the five desktop
`devicelogs-*` captures were re-recorded 2026-12-12 (macOS 26.5, Apple silicon, .NET SDK
10.0.303) for #1100. The tabs now read `IN THIS APP` and `DAQiFi SD CARD` on phones
and tablets. The empty state names both `Record in this app` and `Start recording`. Three
`--determinism` runs agreed on all forty screens. The hashes are from run 1. The other
thirty-one hashes were unchanged from `dbe0d728`. Desktop retains `ON THIS COMPUTER` for
local sessions and uses the same `DAQiFi SD CARD` as mobile for the board.

The two mobile Live Graph screens and `mobile-portrait-5-settings` were re-recorded
2026-12-12 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for #1049 and #1050.
Short screens show the scan status and first result before manual entry. Narrow screens
give the address its own row, also visible behind the Settings drawer. The status
reserves enough lines at the current scale to keep the IP row still during a failed
connection, including the longer device-setup error in the review of #1064. Five runs of
`--determinism` agreed on all forty screens, and the other thirty-seven hashes were
unchanged from `d0e7e813`. The hashes are from run 1.

`mobile-portrait-5-settings` was re-recorded 2026-12-11 (macOS 26.5, Apple silicon, .NET SDK
10.0.303) for the phone ABOUT section (#1004). The Settings drawer has a new ABOUT section below
EXPORT: VERSION, which reads `4.0.2 (capture)`, then the Privacy policy, Open-source licenses and
Support rows. The sections now scroll under the drawer title, and the 24 px side margins are the
ScrollViewer's Padding, so that in phone landscape its scroll bar is in the right margin and not
on the text and the link icons. The other thirty-nine hashes did not move. The hash was recorded
after the merge of `main` at `718626fb` (with #993, whose own note is below), and checked again
after the merge of `main` at `69a39439` (with #988): each time three `--determinism` runs of
the merged tree agreed on all forty, the other thirty-nine matched `main`'s manifest, and the hash
is from run 1. Against the capture before that merge, this screen
differs in 4 pixels by 1 of 255, on the plot card edge behind the scrim (#993). **This screen now shows the app's version, so a version bump in
`Directory.Build.props` moves five screens, not four.**

Nine screens were re-recorded 2026-12-11 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for the
desktop empty states (#988), on top of the #986 manifest below. With no device, Channels, Devices
and DEVICE LOGS say `NO DEVICE CONNECTED`, "over USB or WiFi", and have a `CONNECT A DEVICE` button
(Channels had none, Devices said `+ ADD DEVICE`). Profiles shows one `+ ADD PROFILE`, not two. DEVICE
LOGS hides its empty device row with no device, and its neutral empty states put the icon in the
round badge the other panes use: `desktop-3/4/5` and `desktop-min-3/4/5`, and `devicelogs-1` to `-3`
(`-4` busy and `-5` error keep their own colored icons). The other thirty-one hashes did not move.
Three `--determinism` runs agreed on all forty, and the hashes are from run 1. The same runs check
that the Channels and DEVICE LOGS buttons get the shell's `ShowConnectionDialogCommand` from the
window (`RequireOpensConnectionDialog`).

Five phone screens were re-recorded 2026-12-11 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for
the phone polish (#984). `mobile-portrait-3-storage` and `mobile-landscape-3-storage`: the Logged
Data pivot says `ON THIS PHONE` / `ON THE DEVICE` where it said `APP LOGS` / `DEVICE LOGS`, and the
empty state names the `Record on this phone` switch. `mobile-landscape-1-stream`: the page scroll
bar is in the right margin, not on the Scan button and the plot card. `mobile-portrait-1-stream`
and `mobile-portrait-5-settings` move by antialiasing only (worst channel 1 of 255, on the plot
card edge): the side margins are now the page ScrollViewer's Padding. The other thirty-five hashes
did not move. On the same host, `main` at `f8ad6fb9` reproduced the old manifest on all forty,
three `--determinism` runs of the branch agreed on all forty, and the hashes are from run 1.

Eight screens were re-recorded 2026-12-11 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for the
desktop wording (#986). The Logged Data segments read `ON THIS COMPUTER` and `ON THE DEVICE`
where they read `APP LOGS` and `DEVICE LOGS`, and the empty state names REC: `desktop-2-loggeddata`,
`desktop-min-2-loggeddata` and the five `devicelogs-*` screens, which show the segment strip. The
Manual USB tab reads `PORT` where it read `COM PORT`, and its hint gives the port name of the host
OS (`/dev/cu.usbmodem1101` on macOS): `dialog-connect-manual-usb-error`. The other thirty-two
hashes did not move. Three `--determinism` runs agreed on all forty, and the hashes are from run 1.

`desktop-8-livegraph-settings-flyout` and `desktop-min-8-livegraph-settings-flyout` were
re-recorded again 2026-12-07 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for the Live Graph
Sweep mode (#499). Plot Settings has a new MODE section above TIME WINDOW, which shows "Strip" on
a new install, so the sections under it move down. The other thirty-eight hashes did not move.
Three `--determinism` runs agreed on all forty, and the hashes are from run 1.

`desktop-8-livegraph-settings-flyout` and `desktop-min-8-livegraph-settings-flyout` were
re-recorded 2026-12-07 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for the Live Graph time
labels (#499). Plot Settings has a new TIME LABELS section under TIME WINDOW, and a new install
shows a 10 s window (it showed Auto) and "Time ago" labels. The other thirty-eight hashes did not
move. Five `--determinism` runs agreed on all forty, and the hashes are from run 1.

`desktop-1-livegraph` and `desktop-min-1-livegraph` were re-recorded 2026-12-07 (macOS 26.5, Apple
silicon, .NET SDK 10.0.303) for the Live Graph legend (#888). With no device, the CHANNELS legend now
says `No device connected.` where it said `No channels active yet.` A pixel diff changes only that
line (a 104 x 13 px box in the legend). `desktop-6` to `desktop-9` show the Live Graph behind their
drawer, but the drawer covers the legend, so their hashes did not move. The other thirty-eight
hashes did not move. On the same host, `main` at `ad368e51` reproduced the old manifest on all forty,
three `--determinism` runs of the branch (merged with that `main`) agreed on all forty, and the
hashes are from run 1.

`mobile-portrait-2-channels` and `mobile-landscape-2-channels` were re-recorded 2026-12-06 (macOS
26.5, Apple silicon, .NET SDK 10.0.303) for the Android font size (#865). The empty state's "Scan for
a device on the Live Graph tab to get started" now wraps and is centred, so that it is not cut off
at a larger font size. At the default size it is still one line, and a pixel diff changes only that
line, by antialiasing; it looks the same. The other thirty-eight hashes did not move (the rest of
#865 changes nothing at the default size). Three `--determinism` runs agreed on all forty, and the
hashes are from run 1.

Ten screens were re-recorded 2026-12-06 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for the
stream-only preview (#845). The Live Graph header now has a `START` button beside the record
switch, and the switch's label reads `REC OFF` where it read `LOGGING OFF`: `desktop-1-livegraph`,
and `desktop-6` to `desktop-9`, which show the Live Graph behind their drawer, at both sizes. The
other thirty hashes did not move. On the same host the branch before the merge of `main` at
`4dff3d0d` moved exactly these ten against the manifest of its own base and no other screen, and
five `--determinism` runs of the merged tree agreed on all forty. The hashes are from run 1.

`mobile-portrait-3-storage` and `mobile-landscape-3-storage` were re-recorded 2026-12-05 (macOS
26.5, Apple silicon, .NET SDK 10.0.303) for the shared `paneContent` column (#820, #827). The
column now stretches to the pane width up to its 880 px cap; it was centred and only as wide as its
widest child. With no sessions, the Refresh / Export all / Delete all row now starts at the 16 px
gutter under the pivot strip: by 2 px in portrait, and in landscape from the middle of the pane. The
mobile Profiles screens use the same column, but with no profiles it is empty (the empty state is
in its own centred panel), so their hashes did not move. The mobile DEVICE LOGS pivot also uses the
column, but the sweep does not capture it (the `devicelogs-*` screens are the desktop pane). A
scratch capture of it at 820 px moved only its right edge, by 1 px. The other thirty-eight
hashes did not move. On the same host, the branch with only the Profiles view stretched reproduced
the old manifest on all forty, three `--determinism` runs of the branch (merged with `main` at
`24c08c10`) agreed on all forty, and the hashes are from run 1.

Thirteen screens were re-recorded 2026-12-05 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for
the first connection on desktop (#772). With no device, the Live Graph now says
`NO DEVICE CONNECTED` and shows a `CONNECT A DEVICE` button: `desktop-1-livegraph`, and
`desktop-6` to `desktop-9`, which show the Live Graph behind their drawer, at both sizes. In the
connect dialog, Connect is disabled while nothing is selected (`dialog-connect-wifi-scanning`),
and the one USB device is selected (`dialog-connect-usb-idle`, `dialog-connect-usb-error`; the
harness now seeds that selection, because its seed bypasses the discovery path that makes it).
`main` at `b10be73` reproduced the manifest on all forty on the same host. A pixel diff against
that capture changes only the empty-state block, the Connect button, and the USB tile. The other
twenty-seven hashes did not move. Five `--determinism` runs agreed on all forty, and the hashes
are from determinism run 1.

`devicelogs-2-no-files` to `devicelogs-5-sd-card-error` were re-recorded again 2026-12-05 (macOS
26.5, Apple silicon, .NET SDK 10.0.303) for #815. IMPORT ALL is now disabled unless the card lists
at least one file, so it is dimmed in all four. In the no-card, busy and error states the status
line now says only `USB Connected`, without "SD Card Access Available". The other thirty-six hashes
did not move. Three local `--determinism` runs agreed on all forty, and the hashes are from run 1.

`devicelogs-2-no-files` to `devicelogs-5-sd-card-error` were re-recorded 2026-12-05 (macOS 26.5,
Apple silicon, .NET SDK 10.0.303) for the DEVICE picker text (#776). The picker showed the posed
device's full serial `0000000000000400`; it now shows its short name and connection,
`Device 0400 · USB` (the posed device reports no type, so "Device" stands in for "Nyquist 1"). The
other thirty-six hashes did not move. Three local `--determinism` runs agreed on all forty, and the
hashes are from run 1.

`mobile-portrait-1-stream`, `mobile-landscape-1-stream` and `mobile-portrait-5-settings` were
re-recorded 2026-12-05 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) for the phone connect row
(#783). With no device, the empty plot card has no 360 px floor, so in portrait it no longer
pushes the IP row down. The status line is now under the IP row, keeps the height of three lines
with no device (so the row does not move when the status changes), and the IP box keeps one width.
In landscape the card is shorter and the page scrolls less. The settings screen shows the portrait
stream screen behind its drawer. The other thirty-seven hashes did not move. On the same host,
`main` at `b10be737` reproduced the old manifest on these three screens, three `--determinism`
runs of the branch (merged with `main` at `895bc088`) agreed on all forty, and the hashes are from
run 1. The mobile phase also runs `ip-row-holds-still`, which saves no screen: it fails the run
when the IP box moves between the idle, scanning, no-device and connect-error status texts.

Before it, `rate-notice-while-streaming` (#980) also saves no screen. It runs after
`rate-row-follows-text-size`, and puts the Stream screen in a recording stream with the
lowered-rate notice set, 10000 Hz on the picker and 16 plotted series, at 640x330, 642x334,
820x360, 874x402 and 384x800 with 1.0x text, and at 640x368, 820x360, 874x402 and 384x800 with
1.3x text (the largest `FontScale`). It fails the run unless the notice, Stop and DISCONNECT are
all on screen and the plot keeps a trace area (`LivePlot.TracesHeight`) of at least 1 px. In
landscape it also fails when the notice takes more than one line, or when the ellipsis trims
"Limited to 3518 Hz". A landscape stream hides the status line, so the notice is in the rate row,
in the place of the "Stop recording" hint. Before the side legend (#982), a notice on a line of its
own took all the trace height at 640x330, and a notice that wrapped took it at 640x368 with 1.3x
text.

The mobile phase also runs `small-window-controls` (#1302), which saves no screen. It poses a
connected device at the window sizes that Android split screen and pop-up windows give on a Galaxy
A16 (384 x 832 dp), from 220 to 560 dp wide, and at three full-screen sizes, with 1.0x and 1.3x text:
idle, streaming, recording 16 channels, and logging to the device. It compares the bounds of the
device name, Disconnect, the stream button and the rate picker. It fails the run when two of them
overlap, when Disconnect is less than 20 px from the stream button, when one of them is cut at the
side, when the text of one of the two buttons is cut, when the stream button needs a scroll, when
Disconnect needs one in a window of 280 dp or more in height, when fewer than four characters of the
device name show, or when the plot shows no trace. It also holds the plot, and fails when REC, LIVE
or the recording result cover each other, are less than 44 px, or when the text REC is cut. With
the layout before the fix, 139 of the 168 cases fail: STOP RECORDING covered Disconnect.

The mobile phase ends with `devicelogs-no-device-connect` (#819) and `channels-no-device-scan`
(#1217), which also save no screen. The first opens Logged Data → DEVICE LOGS with no device, and
fails the run when the device picker shows. Both fail the run when the pane shows no shared empty
state with a "Scan for devices" button, or when that button does not show Live Graph and start a
scan. The checks stay offline: before the press they put a WiFi finder that opens no socket in the
shell's finder seam, and no mDNS finder, and they stop the scan again. They run after the last mobile capture because they leave the
Storage pane on DEVICE LOGS.

In landscape the mobile phase also runs `busy-overlay-in-view` (#1327), which saves no screen. It
poses a share at 72% and then a delete over six rows of the phone Logged Data view, in the full shell
at sizes from 384x800 down to 220x220 (the smallest window of Android), with 1.0x and 1.3x text. It
fails the run when the bar, the text or Cancel is not whole on an opaque card inside the pane. For the
share it also fails when the text has no percentage, when the bar is not filled to 72%, or when Cancel
is less than 44 px high in a pane that has the height for it. For the delete it also fails when Cancel
shows or when the bar does not move.

`busy-cover-blocks-input` (#1404) also saves no screen. It raises each busy cover of the two heads over
its real pane: an SD card import and refresh, a load on Logged Data, an export on the phone, and a
firmware upload. It then sends real mouse and key events. It fails the run when a click, Tab or Enter
gets behind the cover, when Cancel does not answer the keyboard and the mouse, or when the focus does
not come back afterwards.

`question-holds-input` (#1425) does the same for each yes/no question of the two heads: the deletes, the
profile switch, the firmware write, the reboot, and the two desktop dialogs. It opens a question with a
real Enter. It fails the run when the held Enter answers, when Cancel does not have the focus, when Enter
or Escape is not a no, when a click gets behind the question, when Tab or Shift+Tab leaves its two answers,
or when the focus does not come back. On the phone a tap on another tab must answer no.
It stops the yes answer before its command, so nothing is deleted.

`take-over-names-the-board` runs a real connect on the phone to a scripted board on a loopback socket, which
answers late. In that time another tab opens and the screen shows another board. It fails the run when the
question does not show over that tab, does not name its own board, or when CANCEL sends a command.

At the end of the mobile phase, `sd-card-busy-card-in-view` (#1347) holds the DAQiFi SD CARD page to
the same rules, because both pages show the same `MobileBusyCard`. It poses the messages of
an import, a CSV export and a refresh, from 412x915 down to 220x220. While a log arrives from the card
the bar must be filled to its percentage (#1252). The other messages have none, so the bar must move. A small pane can show the first word ("Importing…") and not the message, but no text may be cut.

`mobile-portrait-1-stream`, `mobile-landscape-1-stream` and `mobile-portrait-5-settings` were
re-recorded 2026-11-29 for the Live Graph tablet layout (#742). The phone stream screen's column
now stretches to the window width (it was centred and only as wide as its widest text), and the
plot fills the free height instead of a fixed 360 px. In portrait the plot now reaches down to the
status line. In landscape the window is short, so the plot keeps its 360 px minimum and the page
scrolls, and the column is wider. The settings screen shows the portrait stream screen behind its
drawer. The other thirty-seven hashes did not move. The new hashes are the bytes that five CI
`--determinism` runs agreed on, on macOS 26.7.2 (runner image `macos26/20261123.0526.1`), at
`034bfc9`, the branch head on `main` at `bb49979`. On macOS 26.5 (Apple silicon, .NET SDK
10.0.303), three local `--determinism` runs of the same tree agreed on all forty, and their run 1
passed `--check-captured` against this manifest.

Ten desktop screens were re-recorded 2026-11-29 (macOS 26.5, Apple silicon, .NET SDK 10.0.303)
for the Live Graph pause and time window (#499): `desktop-1-livegraph`, `desktop-6` to
`desktop-9`, and the same five at the minimum size. The Live Graph toolbar has a new Pause button
at its left end, and the drawer screens show that toolbar behind the drawer. `desktop-8` and
`desktop-min-8` also show the plot settings' new TIME WINDOW section, the rename of PRECISION to
Y-AXIS DECIMALS, and the sections in a scroll viewer under the header. At the minimum size the
decimals slider is below the fold and the drawer now scrolls to it, so the mono-font digit from
the entry below is not in view there. `desktop-8` shows that digit in Menlo. The recording was
taken on the branch merged with `main` at `cc81958`. The other thirty hashes are `main`'s, byte
for byte. Five `--determinism` runs agreed on all forty, and the hashes are from determinism run 1.

Nine screens were re-recorded 2026-11-29 (macOS 26.5, Apple silicon, .NET SDK 10.0.303) because
`FontFamily="Consolas"` now draws in Menlo on macOS (`Daqifi.Avalonia/Services/AppFonts.cs`,
which the harness calls like the app heads do). Before, macOS had no Consolas and drew Helvetica.
The nine screens: `desktop-8-livegraph-settings-flyout` and `desktop-min-8-livegraph-settings-flyout`
(the precision value), `devicelogs-2` to `-5` (the device serial number), and
`dialog-connect-usb-idle`, `dialog-connect-usb-error` and `dialog-connect-manual-usb-error` (the
device name on the USB tile, and the port text box on the Manual tab). The other thirty-one hashes did not move. That includes the mobile
screens, which use `MonoFontFamily`: it already drew Menlo on macOS. `main` at `0147f21`
reproduced the manifest on all forty on the same host, five `--determinism` runs agreed on all
forty after the change, and the hashes are from determinism run 1. Checked again after merging
`main` at `7d5de13` into the branch: that `main` reproduced its own manifest on all forty, the
merged tree passed five `--determinism` runs, and the same nine screens, and no others, differed.

`dialog-export-configure` was re-recorded 2026-11-29 (macOS 26.5, Apple silicon, .NET SDK
10.0.303): the Export Location box is now enabled, so the user can type a path, and it no longer
draws in the greyed disabled style. The other thirty-nine hashes did not move. Three
`--determinism` runs agreed on all forty after the change, and the hash is from run 1.

`desktop-6-settings-drawer`, `desktop-min-6-settings-drawer`, `mobile-landscape-1-stream` and
`mobile-portrait-1-stream` were re-recorded 2026-11-29 (macOS 26.5, Apple silicon, .NET SDK
10.0.303) for the version change from 3.3.0 to 4.0.0 (#709). These are the four screens that show
the app's version: the settings drawer reads `4.0.0 (capture)` and the phone stream screen reads
`v4.0.0`. A pixel diff against the 3.3.0 capture changes only the box around that text. The other
thirty-six hashes did not move. On the same host and tree, with the version set back to 3.3.0, the
capture reproduced the manifest on all forty. The new hashes are the same bytes that five CI
`--determinism` runs agreed on, on macOS 26.7.2, at `78293a9`.

The same four screens were re-recorded 2026-12-02 for the version change from 4.0.0 to 4.0.1
(#757): the settings drawer now reads `4.0.1 (capture)` and the phone stream screen `v4.0.1`. The
other thirty-six hashes did not move. The new hashes are the bytes that five CI `--determinism`
runs agreed on, on macOS 26.7.2 (25G332), arm64, runner image `macos26/20261123.0526.1`, at the #757 head
`179897eb`. No pixel diff was made for this change; the portrait stream capture was looked at and
shows `v4.0.1`.

The same four screens were re-recorded 2026-12-04 for the version change from 4.0.1 to 4.0.2
(#766): the settings drawer now reads `4.0.2 (capture)`. The other thirty-six hashes did not move.
The new hashes are the bytes that five CI `--determinism` runs agreed on, on runner image
`macos-26-arm64/20261130.0538.1`, at the #766 head `815b28fa`. No pixel diff was made for this
change; the desktop settings drawer capture was looked at and shows `4.0.2 (capture)`.

`dialog-connect-usb-idle` and `dialog-connect-usb-error` were re-recorded 2026-11-29 (macOS
26.5, Apple silicon, .NET SDK 10.0.303) for the Avalonia 12.1.6 -> 12.2.0 bump. The device name
on the USB tile is `FontFamily="Consolas" FontWeight="Medium"`. macOS has no Consolas, so the
text falls back to another font. Avalonia 12.1.6 drew that fallback at the regular weight, and
12.2.0 applies the requested weight, so the name is now visibly heavier. No XAML changed. The
other thirty-eight hashes did not move: `main` at `b0ad3be` reproduced the manifest on all forty
on the same host, five `--determinism` runs agreed on all forty after the bump, and the hashes
are from determinism run 1.

`desktop-6-settings-drawer` and `desktop-min-6-settings-drawer` were re-recorded again
2026-11-20 for the #346 review: the version row now shows the short commit in a Release build
too, and `run.sh` builds the capture with `SourceRevisionId=capture` (see "Go through `run.sh`"
above), so the row reads `3.3.0 (capture)`. Those two are the only screens that show the
version. The other thirty-eight hashes did not move. The pre-change capture of this branch merged
with `origin/main` (`6a2ee8f`, with #659's harness) reproduced the manifest on all forty, five
`--determinism` runs agreed on all forty after the change with every drawer settled in 2 rounds,
and the hashes are from determinism run 1.

Four desktop screens were re-recorded 2026-11-20 (macOS 26.5, Apple silicon, .NET SDK 10.0.303)
for #346. `desktop-6-settings-drawer` and `desktop-min-6-settings-drawer` show the new UPDATES
section below EXPORT, with the app's version. The harness sets no update service, so the section
shows the version only; its state line and buttons are hidden there, as on a platform that does
not update itself. `desktop-7-notifications-flyout` and `desktop-min-7-notifications-flyout` show
the new empty-bell sentence, which also names app updates. The other thirty-six hashes did not
move. The pre-change capture at `origin/main` (`031775e`) reproduced the manifest on all forty.
After the change, every saved frame agreed over eleven runs, and the hashes are from a
determinism run 1. The host was loaded (load 4 to 6) and `desktop-min-6` was refused 2 px short
of open in four of the eleven runs; a load-matched `origin/main` control refused `desktop-min-6`
and `-7` the same way. That was #657, and #659 has since removed the pane's transition from the
capture, so the slide can no longer cause that refusal (see the sixth settle problem above). A
drawer that is refused short of open now needs a look. A version
bump in `Directory.Build.props` now moves these two settings-drawer screens too, as it already
moves the mobile stream screens.

Twelve desktop screens were re-recorded 2026-11-19 (macOS 26.5, Apple silicon, .NET SDK 10.0.303)
for #616: with no data, the Live Graph and Logged Data plots are hidden, and each pane shows the
app-wide empty state (`emptyBadge` / `emptyTitle` / `emptyBody`) where it drew an invented 0 to 100 V
grid. They are the twelve #585 moved, every screen that showed an empty plot frame:
`desktop-1-livegraph`, `desktop-2-loggeddata`, and the four drawers and flyouts that open over the
Live Graph (`-6` to `-9`), each also as `desktop-min-*`. The Device Logs, dialog and mobile screens
are unchanged. The pre-change capture at `origin/main` (`93e721a`) reproduced the manifest on all
forty, the post-change capture differed on exactly these twelve, five `--determinism` runs agreed on
all forty after the change, and the hashes come from determinism run 1. On a loaded host (load 5 to
9) this tree refused a `desktop-min-6`/`-7` frame with the pane 2 px short of open far more often
than `main` did. #657 removed the pane's transition from the capture, so the slide can no longer
cause that refusal; see the sixth settle problem above.

Three dialog screens were re-recorded 2026-11-14 (macOS 26.5, Apple silicon, .NET SDK 10.0.302)
for #631: `DarkSecondaryButton` and `DarkPrimaryButton` now apply the `Padding="16,6"` they
always set. `dialog-export-configure` shows the visible change: its Browse button has no fixed
width, so it grew from the width of its text to the text plus 16 px at each side.
`dialog-firmware-uploading` and `dialog-firmware-close-refused` moved by about one pixel only: the
Browse label in their fixed 75 px button is now centred inside the padded area, not inside the
whole button. The other thirty-seven hashes did not move. The pre-change capture at `origin/main`
(`99cc6be`) reproduced the manifest on all forty, five `--determinism` runs agreed on all forty
after the change, and the hashes are from run 1.

The eight drawer screens (`desktop-6` to `-9` and `desktop-min-6` to `-9`) were re-recorded
again 2026-11-14 for #615, on top of the #613/#618/#619 recording below: the settings drawer
moved into the SplitView pane beside the three flyouts, all four share one `DrawerHeader`, one
section style and one light-dismiss scrim. `desktop-6-settings-drawer` is now the fourth user of
the `PART_PaneRoot` end-state check, because the settings drawer slides like the others. The
other thirty-two hashes are unchanged against the #624 capture, and five `--determinism` runs
agreed on all forty after the change. The eight were captured again after #585's time axis
reached #624, on the merged tree, since every one of them shows the Live Graph plot behind its
panel.

Thirty-six of the forty screens were re-recorded 2026-11-14 (macOS 26.5, Apple silicon, .NET SDK
10.0.302) for the visual-consistency change (#613, #618, #619). Three causes, one recording:
`FluentTheme` now has a palette whose `Accent` is the brand `#119EDA`, so every stock toggle,
radio, slider and progress bar moved off Fluent's `#0078D7` (#613); the top bar on both heads
uses outline glyphs and capital labels, and every desktop and Device Logs screen draws that bar
(#618); and the phone portrait bottom bar has icons and an active indicator (#619). The four
unchanged screens are the `dialog-connect-*` captures: the connect dialog draws its own Accent
pills and has no stock accent control, which is the measurement that the palette moved only
what it was meant to. The pre-change capture reproduced the then-committed manifest on all
forty, and five `--determinism` runs agreed on all forty after the change; the hashes are from
run 1. Two earlier attempts on a loaded host (load average 6-15, a sibling perf benchmark
running) failed on the known `desktop-min-7` 379/380 drawer race and saved nothing. After review,
the primary dialog button's label went from white (3.03:1 on the brand blue) to the dark `Surface`
token (6.33:1), and the four dialog screens that draw it (`dialog-export-configure`,
`dialog-export-failed`, `dialog-firmware-uploading`, `dialog-firmware-close-refused`) were
re-recorded once more, on a tree with `main` at `19f83df` merged in; the other thirty-six hashes
did not move, and five `--determinism` runs agreed on all forty.

The twelve screens that #585 (below) and the visual-consistency change (above) both re-recorded
— `desktop-1`, `-2`, `-6`, `-7`, `-8`, `-9` and their `desktop-min-*` twins — were captured once
more on the merged tree (`main` at `5cd8abd` merged into the visual-consistency branch), because
neither side's hash describes a frame with both the clock-format time axis and the brand-blue,
outline-icon chrome. A line merge of the two manifests would have been green on neither side.
Five `--determinism` runs agreed on all forty; the hashes are from run 1.

Twelve desktop screens were re-recorded 2026-11-14 (macOS 26.5, Apple silicon, .NET SDK
10.0.302) for #585, which gives both plots an elapsed-time axis: the title reads
`Elapsed time (m:ss)` instead of `Time (ms)`, and the empty frame spans `0:00` to `1:00` instead
of 0 to 100. The twelve are every screen that shows a plot frame, at both window sizes:
`desktop-1-livegraph`, `desktop-2-loggeddata`, and the four drawers and flyouts that open over the
Live Graph (`-6-settings-drawer`, `-7-notifications-flyout`, `-8-livegraph-settings-flyout`,
`-9-summary-flyout`), each also as `desktop-min-*`. The mobile screens draw no time axis and are
unchanged. The pre-change capture at `origin/main` reproduced the manifest on all forty screens,
the post-change capture differed on exactly these twelve, five `--determinism` runs agreed on all
forty after the change, and the hashes come from determinism run 1 on the branch.

`dialog-connect-usb-idle` and `dialog-connect-usb-error` were re-recorded 2026-11-10 (macOS 26.5,
Apple silicon, .NET SDK 10.0.302) for #493, which shows a device serial in the 16-digit hex form
`*IDN?` reports instead of the stored decimal. They are the only two screens in this manifest that
render a serial: the seeded USB device's `1024` now reads `0000000000000400`. The pre-change capture
reproduced the then-committed manifest on all forty screens, and five `--determinism` runs agreed
on all forty after the change.

`devicelogs-2-no-files`, `devicelogs-3-no-sd-card`, `devicelogs-4-device-busy` and
`devicelogs-5-sd-card-error` were re-recorded 2026-11-11 (macOS 26.5, Apple silicon, .NET SDK
10.0.302) for the same issue, after review. Their DEVICE selector names the seeded device by
`DeviceDisplayName`, which falls back to the serial when a device has no friendly name, and that
fallback now uses the hex form: `1024` reads `0000000000000400`. `devicelogs-1-no-device` has no
device and is unchanged. Measured on a tree with `main` merged in: the pre-change capture matched
the manifest on all forty screens, the post-change `--check-baseline` failed on exactly these four
of forty, and five `--determinism` runs agreed on all forty after the change. The four hashes come
from determinism run 1.

`dialog-firmware-close-refused` was added 2026-11-10 (macOS 26.5, Apple silicon, .NET SDK
10.0.302) for #539. It is a new line, not a re-record: the other thirty-nine hashes are
unchanged, `dialog-firmware-uploading` among them, although the scrim it shows gained a row
for the notice. That row is `Auto` and the notice is hidden until a close is refused, so the
scrim lays out as before. Five `--determinism` runs agreed on all forty screens.

The five **portrait** mobile screens were re-recorded 2026-10-29 (macOS 26.5 / 25F71, Apple
silicon, .NET SDK 10.0.302) for #361, which takes the theme's 11px-a-side button padding off
the portrait bottom-nav buttons and carries their labels as `TextBlock`s that wrap and trim.
Five hashes moved — `mobile-portrait-1` through `-5`, which are every screen in this manifest
that renders the bottom bar — and the other thirty-four are byte-for-byte unchanged, the four
`mobile-landscape` screens among them. That split is the measurement, not a claim: landscape
draws the rail instead of the bar and the change does not reach it. Within the five, the diff
against the pre-change capture is 884 pixels on `mobile-portrait-1-stream`, all inside
`y 754..767` — one text line of the bar, on a 384x800 screen.

Nothing is newly legible here. 384 logical px gives each of four cells 96, and the issue was
filed from 360, where they get 90; at 384 all four labels already fit and the recorded shift is
the sub-pixel recentring that follows from the content box going 74px wide to 92. The screen
that reproduces #361 is not in this manifest and cannot be — the harness renders one portrait
size, the Galaxy A16's — so the fix itself is evidenced on the phone, in the pull request, and
what these five hashes gate is that it moved the bar and nothing else. Five `--determinism`
runs agreed 39/39 after the change, and the pre-change capture reproduced the then-committed
manifest on all 39, so the bytes replaced here are the ones that were shipping.

Seven screens were re-recorded 2026-09-05 (macOS 26.5, Apple silicon, .NET SDK 10.0.302) for
the empty-state consolidation: the five desktop panes that hand-rolled the badge/title/sentence
pattern with literal attributes — Devices, Channels, Logged Data, Profiles and Device Logs — now
use the app-wide `emptyBadge`/`emptyTitle`/`emptyBody` classes the mobile panes and both flyouts
already use. It is a **visual** change, not a pure refactor, and was taken deliberately: the
title is SemiBold at `FontSizeSmall` rather than Bold at a hardcoded 11, the body is
`TextSecondary` at `FontSizeBody` rather than Light `TextPrimary`, the badge loses a 1px
`BorderDim` rim, and `emptyBody`'s `MaxWidth` went 360 → 420. Four desktop screens moved
(`desktop-2`, `-3`, `-4`, `-5`) — four and not five because Device Logs is a pivot *inside* the
Logged Data pane and no screen in this manifest selects it, so that fifth conversion is the one
part of the change the visual gate does not cover and was checked by rendering it by hand.
Three mobile **landscape** screens moved too
(`mobile-landscape-2`, `-3`, `-4`), because 820 logical px is wider than either `MaxWidth` cap
and so the cap is what binds there; portrait is 384 and its own content width binds first, which
is why no portrait screen moved. The other eighteen are byte-for-byte unchanged against the
pre-change capture, and that capture reproduced the then-committed manifest on all 25 — so the
attribute soup is what was shipping rather than an artifact of the harness. Five
`--determinism` runs agreed 25/25 before the change and five after.

The recording is **not** single-host. On the PR that made it the `macos-latest` runner — macOS
**26.6.2** (25G83), arm64, image `macos26/20260831.0337.3`, a different machine on a different
macOS build from the 26.5 Mac that recorded it — passed its own five-run determinism check
25/25 and then reproduced this manifest, all seven new hashes included. So the shift these
seven screens record is a property of the change rather than of the host that captured it.

The two unchanged screens worth naming are `desktop-7-notifications-flyout` and
`desktop-9-summary-flyout`: both render their empty states through these same classes as of
#258 and #249, and both are byte-identical across the change. That is the measurement behind
the claim that the `MaxWidth` bump is inert at flyout width — the pane is narrower than either
cap — rather than an assumption about it.

`mobile-landscape-3-storage.png` was captured **after** #252 (PR #265) landed, and is the one
line here that had to be. The two changes collided on it: #252 removes the pane heading and a
48px margin from the same view whose empty-state sentence this re-flows, so the hash each had
recorded independently described a rendering that would not exist once both were in. Measured
rather than assumed — the pre-#252 capture of that screen does not match the post-#252 one, and
a line-level merge of the two manifests would have been green on neither side. The whole
recording above was therefore taken on the merged tree, against a base that already contained
#252 and #262. `mobile-portrait-3-storage` is #252's alone: portrait is inert for this change,
so it is byte-identical here and keeps the hash #252 gave it.

The general rule this is an instance of: a hash records a rendering of a **base commit**, not of
a diff. Two PRs that re-record the same screen cannot be merged line-wise, and neither can a PR
whose branch has fallen behind — every gate here stays green on a stale base, because the
manifest in the tree is stale in exactly the same way.

`macos-arm64.sha256` was extended 2026-09-05 for #241 (macOS 26.5, Apple silicon, .NET SDK
10.0.302) with `dialog-firmware-uploading.png` — the bootloader dialog's upload scrim, whose
new Cancel button is reachable only through a reflection binding and so is invisible to every
other check in the repo. Five `--determinism` runs agreed 25/25, and the same capture
reproduced the previous manifest on **all 24** existing hashes, byte for byte: the recording
is purely additive, and the change that motivated it moved nothing that was already gated.

`desktop-7-notifications-flyout.png` alone was re-recorded 2026-09-05 for #250 (macOS 26.5,
Apple silicon, .NET SDK 10.0.302), which gives the notifications flyout the named empty state
every other pane already has instead of a blank panel. **One** hash moved: the other
twenty-three are byte-for-byte unchanged against the pre-fix capture. The pre-fix capture
matched the then-committed manifest on all 24 — so the blank panel is what was shipping,
rather than an artifact of the harness — and five `--determinism` runs agreed 24/24 after the
change.

Those two recordings were made independently in separate open PRs and both counts above
are as-of that PR: after both land the manifest lists **25** screens, `desktop-7` carries
#250's post-fix hash, and #241's addition is the twenty-fifth line. The two changes touch
different lines of `macos-arm64.sha256` — one appends, one rewrites — so the merged
manifest is the union, and `--check-baseline` on the merged tree is 25/25.

`desktop-9-summary-flyout.png` alone was re-recorded 2026-09-03 for #228 (same host and
environment as the #213 line below), which unclips the Log Summary SETTINGS label and
moves Reset off the status toggle. **One** hash moved: the other twenty-three, including
every mobile and dialog screen, are byte-for-byte unchanged against the pre-fix capture —
which is the evidence that a fix inside one flyout's grid did not reach anything else.
Five `--determinism` runs agreed 24/24 before the change and five after, and the pre-fix
capture matched the then-committed manifest on all 24, so the recorded bytes are the ones
that were shipping. The recording is **not** single-host: on the PR that made it, the
`macos-latest` runner (macOS 26.5.2 / 25F84, `macos26/20260728.0273.1`) passed its own
five-run determinism check 24/24 and then reproduced this manifest, new hash included —
so the cross-machine agreement described further down holds for the re-recorded screen
too, rather than being inherited from the recording that preceded it.

`desktop-2-loggeddata.png` alone was re-recorded 2026-09-05 for #251 (macOS 26.5, Apple
silicon, .NET SDK 10.0.302), which stops collapsing the Logged Data plot when no session is
selected, so the region draws the same empty labelled axes Live Graph already draws instead
of a featureless black rectangle. **One** hash moved: the other twenty-three are
byte-for-byte unchanged against the pre-fix capture, and the pre-fix capture matched the
then-committed manifest on all 24 — so the void is what was shipping rather than an artifact
of the harness. Five `--determinism` runs agreed 24/24 after the change. Deliberately placed
below the #228 paragraph rather than at the top of this list: #250 was re-recording
`desktop-7` in a separate open PR at the same time, and the two entries land in different
hunks this way. Both touch `macos-arm64.sha256`, but on different lines.

`mobile-landscape-3-storage.png` **and** `mobile-portrait-3-storage.png` were re-recorded
2026-09-05 for #252 (macOS 26.5, Apple silicon, .NET SDK 10.0.302), which stops the mobile
Storage pane pushing its empty state below the fold. **Two** hashes moved, and they are the
two orientations of the one view that changed — every other screen in the manifest is
byte-for-byte unchanged against the pre-fix capture, and that pre-fix capture matched the
then-committed manifest on every screen it lists, so the clipped empty state is what was
shipping rather than an artifact of the harness. Five `--determinism` runs agreed after the
change. This is the first entry in this list to move **two** screens, and the pair is the
point rather than a slip: the fix is orientation-agnostic — nothing about it is gated on
landscape — so the portrait rendering of the same pane necessarily moves with it, and a
recording that touched only the landscape screen would be recording half of what changed.
The recording is **not** single-host: on the PR that made it the `macos-latest` runner — macOS
**26.6.2** (25G83), arm64, image `macos26/20260831.0337.3` — passed its own five-run
determinism check and then reproduced this manifest, both new hashes included.
Deliberately placed between the #251 and #213 paragraphs: three other open PRs were writing
to this file at the same time, at the head of this list and at its foot, and this position
keeps every entry in a hunk that does not touch the others. No screen count is stated above
because one of those PRs adds a screen; the counts in the neighbouring paragraphs are true
as of the recordings they describe.

`macos-arm64.sha256` was extended 2026-09-03 for #213 (macOS 26.5 build 25F71, Apple
silicon, .NET SDK 10.0.302, Avalonia 12.1.1) with the six `dialog-*` screens, after 10
consecutive `--determinism` runs on that host agreed 24/24. That recording is **purely
additive**: all eighteen existing hashes are byte-for-byte unchanged, which is the evidence
that adding the dialog phase moved nothing that was already gated.

It was re-recorded 2026-09-02 for #201 on the same host, after 20 consecutive
`--determinism` runs. Fifteen of the eighteen hashes were unchanged from the 2026-09-01
recording against `6834469`; the three `SplitView` flyouts moved by the six pixels each that
#201 is about. No other host has a baseline **file**, and a second Apple-silicon host does not
want one: it wants to match this one, which since #188 is what CI checks on every pull
request. The mode still tells you how to record a baseline for a genuinely new OS+arch,
and still refuses to invent a comparison without it.

`desktop-9-summary-flyout.png` alone was re-recorded 2026-09-05 for #249 (macOS 26.5, Apple
silicon, .NET SDK 10.0.302), which takes the Log Summary flyout off the last MahApps-blue
GroupBox header left in the app and onto the full-bleed section, grey caps label and pill
button its sibling Plot Settings flyout already uses, and gives its device region a named
empty state instead of two thirds of a pane of bare panel. **One** hash moved: the other
twenty-three, every mobile and dialog screen included, are byte-for-byte unchanged against
the pre-fix capture, and that pre-fix capture matched the then-committed manifest on all 24
— so the unstyled pane is what was shipping rather than an artefact of the harness. Five
`--determinism` runs agreed 24/24 after the change. The recording is **not** single-host: on
the PR that made it the `macos-latest` runner — macOS **26.6.2** (25G83), arm64, image
`macos26/20260831.0337.3`, a newer OS build than either this manifest's recording Mac or the
runner that confirmed the #228 recording — passed its own five-run determinism check 24/24 and
then reproduced this manifest, new hash included. Deliberately placed at the foot of this list
rather than at its head: three other open PRs were writing to this file at the same time (one
adding a screen, two re-recording `desktop-7` and `desktop-2`), and this position keeps all
four entries in hunks that do not touch. In the manifest itself the four are on different
lines for the same reason.

`macos-arm64.sha256` was extended 2026-09-05 for #253 (macOS 26.5, Apple silicon, .NET SDK
10.0.302) with the nine `desktop-min-*` screens — the desktop sweep repeated at
`MainWindow`'s own declared `MinWidth=720 MinHeight=480`, see [Window
size](#window-size-and-the-theme-the-whole-manifest-assumes). The recording is **purely
additive**: every screen the manifest already listed is byte-for-byte unchanged against a
capture taken from the unmodified tree (first at `acc5886`, and re-confirmed at `84ceb05`
after the rebase described below), which is the evidence that adding a
second sweep — and the settle-rule change it needed — moved nothing that was already gated.
Six `--determinism` runs agreed on all of them afterwards, against a pre-fix run in which
`desktop-min-7` and `desktop-min-9` flipped about one run in three. The nine new lines land
in one contiguous block between `desktop-9-*` and `dialog-*`, touching no existing line.
Deliberately placed at the foot of this list: three other open PRs were writing near the head
of the manifest at the time.

The recording is **not** single-host: on the PR that made it the `macos-latest` runner — macOS
**26.6.2** (25G83), arm64, image `macos26/20260831.0337.3`, a newer OS build than the recording
Mac's 26.5 — passed its own five-run determinism check **34/34** and then reproduced this
manifest, all nine new hashes included. So the settle-rule change reproduces across machines
too, which matters more here than for a pure re-recording: a rule about *when* a frame is still
enough to keep is exactly the kind of thing that could have been tuned to one machine's timing.

**Four of those nine lines were then re-recorded 2026-09-06 against `84ceb05`** (macOS 26.5,
Apple silicon, .NET SDK 10.0.302 — the same host as the entry above), and the reason
is the rule this section opens with, arriving for real: a hash records a rendering of a **base
commit**, not of a diff. The nine were first captured at `acc5886`; the empty-state
consolidation (#276) landed on `main` afterwards and restyled the five desktop panes, so
`desktop-min-2-loggeddata`, `-3-channels`, `-4-devices` and `-5-profiles` — the four
minimum-size screens that photograph four of those panes — described a rendering that no longer
existed. Nothing warned: `git merge` is clean (the two manifest hunks do not touch), the
mergeability badge is computed pairwise against `main`, and the branch's own green CI run
predates the merge. **`--check-baseline` on the merged tree is what found it**, failing on
exactly those four and passing the other thirty.

The delta is #276's change and nothing else, and the set correspondence is the proof: the four
full-size panes #276 re-recorded (`desktop-2`, `-3`, `-4`, `-5`) map one-to-one onto the four
minimum-size screens that moved, and the five desktop screens #276 left alone map onto the five
`desktop-min-*` that stayed byte-identical. Measured on the two screens where both sizes were
captured either side of the merge, the pixel delta is *the same count at both sizes* —
`desktop-2`/`desktop-min-2` differ by 3,733 px, `desktop-3`/`desktop-min-3` by 6,280 px — which
is what a recolour and a font-size step on centred content should do when the window shrinks
around it. Nothing clips, overlaps or falls below the fold at 720x480; the visible change is
Logged Data's sentence going 13 → 15px and `TextPrimary` → `TextSecondary`, with room to spare.
Five `--determinism` runs agreed **34/34** on the merged tree before the four were re-recorded
from that run's `r1`, and the four hashes reproduce a second host's independent capture of the
same tree byte for byte.

`macos-arm64.sha256` was extended 2026-09-07 for #280 (macOS 26.5 build 25F71, Apple silicon,
.NET SDK 10.0.302) with the five `devicelogs-*` screens — the Logged Data pane's DEVICE LOGS
tab in each of its empty states, see [Device Logs](#device-logs). The recording is **purely
additive**: every screen the manifest already listed is byte-for-byte unchanged against the
capture that produced these five, all thirty-four of them, which is the evidence that adding
a phase that poses a connected device onto the shared `MainWindow` moved nothing that was
already gated. Five `--determinism` runs agreed **39/39** on the changed tree, and the five
hashes were recorded from that run's own `r1`. The five new lines land in one contiguous
block between `desktop-min-9-*` and `dialog-*`, touching no existing line — `devicelogs`
sorts there because `s` &lt; `v` and `e` &lt; `i`.

The recording is **not** single-host: on the PR that made it the `macos-latest` runner — macOS
**26.6.2** (25G83), arm64, image `macos26/20260831.0337.3`, a different machine on a newer macOS
build than the 26.5 (25F71) Mac that recorded it — passed its own five-run determinism check
**39/39** and then reproduced this manifest, all five new hashes included. That matters a little
more here than for a pure re-recording: four of these five screens are rendered from a *posed*
view-model, and "the pose is reproducible on the machine that wrote it" would be a much weaker
claim than the one every other line in this file makes.

What it does not establish is anything about these five states at the minimum window size, which
are not captured — see the one-size note in [Device Logs](#device-logs).

**A mismatch is a prompt, not a verdict** — re-read that environment line first. In CI
the same applies with one addition: the baseline step prints the runner's macOS build and
image version on **every** run, green ones included, so a red one can be read against the
last green one instead of guessed at. In order of likelihood, red means a UI change whose
commit did not re-record the manifest, a real visual regression, or the `macos-latest`
image having moved under us — the third being the one your own Mac cannot reproduce.
There is a fourth, and it is the interesting one: a red that does **not** reproduce is a
capture race that survived five determinism samples (which miss a 50/50 per-run flip
about 6% of the time), i.e. a fourth instance of the defect class #179 and #201 each
turned out to be. That wants a ticket, not a re-run. The
PNGs themselves are deliberately *not* committed: the harness is deterministic, so they
are exactly regenerable from any commit, and 640 KB of binaries per recording would be
permanent git weight for data that has a one-command source. Re-record after an intended
UI change with `shasum -a 256 *.png` from the capture dir, in the same commit as the
change, and update the environment line above with it.

**Record a baseline only after `--determinism` passes on that host.** A baseline taken
from a host that races its own animations bakes one arbitrary frame in as the truth.

**Cross-*machine* reproducibility is measured now, and it holds** (#188). A GitHub
`macos-latest` runner — a different Apple-silicon machine on a different macOS build
(26.5.2 / 25F84, image `macos26`, against 26.5 / 25F71 on the recording Mac) —
reproduced all eighteen hashes byte for byte, and does so on every pull request as part
of the macOS job — which is what will settle the same question for the seven dialog screens
added in #213. So the manifest's OS+arch name is earned rather than assumed, and it
stays earned: the day two Apple-silicon hosts stop agreeing, a red tick says so.

Why that works is worth knowing, because it is what makes the name reasonable in the
first place: the render is headless *software* Skia with an embedded Inter font and
HarfBuzz shaping, every piece of it from a pinned package, so very little about the host
is on the path to a pixel.

Two hosts is still not every host. If `--check-baseline` fails on a **third** machine,
the environment line above is the first thing to compare — but "the UI regressed" is now
a likelier reading than it was, because a mismatch has to explain why two machines
agreed and yours does not.

## Implementation notes / gotchas

These cost real time to discover — leaving them here:

- **`IClassicDesktopStyleApplicationLifetime` is not user-implementable** (Avalonia
  seals it with an internal member). Use the real `ClassicDesktopStyleApplicationLifetime`
  from `Avalonia.Desktop` and `SetupWithLifetime(...)` — windowing stays headless as
  long as you never call `UsePlatformDetect`.
- **The original app's assembly name is `DAQiFi`**, not `Daqifi.Desktop` (that's only
  the C# namespace). Pack `;component` URIs therefore use `/DAQiFi;component/...`.
- **`Application.ResourceAssembly` can't be set after WPF init** (throws). The original
  `App.xaml` merges an entry-relative `"/Resources/DesignTokens.xaml"`; when the app is
  *hosted* from this harness the entry assembly is the harness, so `WpfCapture/Resources/DesignTokens.xaml`
  is a shim that re-merges the real dictionary by explicit `/DAQiFi;component/...` URI.
- **Every leading-slash pack URI in a window the app shows during startup resolves into
  `WpfCapture`, not `DAQiFi`.** Two exist: `App.xaml`'s `/Resources/DesignTokens.xaml`
  (shimmed above) and `MigrationStatusWindow.xaml`'s `<Image Source="/Images/DAQiFi.png">`,
  which pops whenever the DB has pending migrations — deterministic on a fresh
  `%LocalAppData%\DAQiFi` DB, or once the port's applied migrations lag the sibling's.
  `WpfCapture.csproj` links the real `Images/DAQiFi.png` in at that logical path so the
  window loads instead of crashing the leg with "Cannot locate resource images/daqifi.png".
  If the app grows a third startup-window entry-relative URI, shim it here too.
- Faithful pixels need `UseSkia()` + `UseHeadless(new AvaloniaHeadlessPlatformOptions
  { UseHeadlessDrawing = false })`. Capture with a fresh `RenderTargetBitmap`, **not**
  `window.CaptureRenderedFrame()` — that one reads the headless framebuffer, which the
  compositor updates in place a dirty region at a time, so its contents depend on the
  redraw history and not only on the tree (#201, and the long note on `Encode`).
- **`AvaloniaCapture` declares no `RuntimeIdentifier`, and that is load-bearing.** A
  pinned RID does not merely bias the pixels — it makes the harness unrunnable on
  every other host, because the build produces that platform's apphost and only that
  platform's native assets. RID-less, NuGet still lays every package's natives out
  under `runtimes/<rid>/native` and the host picks the right ones through `deps.json`,
  so one source tree captures on macOS, Linux and Windows from the same `dotnet run`.

## Side effects (both harnesses boot the REAL app)

Faithful captures require booting the real app's DI + services, so a capture run has the
same side effects as launching the app once. The Avalonia harness is isolated from your
real state (both gaps below were closed in issue #18):

- **Isolated data dir / DB.** The harness sets `DAQIFI_DATA_DIR` to a throwaway `.appdata`
  subdirectory of the run's output dir, which the app honors before migrating, so a capture run
  reads/migrates an isolated DB and never touches the `%LocalAppData%\DAQiFi\DAQiFiDatabase.db`
  a normal dev run uses. (It's cleaned with the rest of the output dir; delete it to reset.)
- **No hardware discovery.** Under `DAQIFI_TEST_MODE=1` the app skips starting
  `BootloaderWatcher`, so a capture no longer takes an *exclusive* HID handle on a device
  sitting in bootloader mode — it's safe to run alongside a HID-bootloader flash. Serial and
  WiFi discovery are not running either, and **this is load-bearing, not incidental** — a
  capture that saw a real device would render its serial number or IP, and that screen would
  then differ run to run for reasons that have nothing to do with the UI. Re-checked on macOS
  on 2026-09-01 with a board attached on `/dev/cu.usbmodem1101`: `desktop-4-devices.png` shows
  the empty "NO DEVICES CONNECTED" state, and all 18 screens were byte-identical across twelve
  runs.

  What guarantees it is that **discovery is a separate call from construction**.
  `ConnectionDialogViewModel`'s constructor starts nothing; `StartConnectionFinders()` does,
  and its only caller is `DaqifiViewModel.ShowConnectionDialogAsync`. Since #213 the harness
  *does* construct `ConnectionDialog` (see [Dialogs](#dialogs)) — so the guarantee is no
  longer "the harness never touches that dialog", it is that **no capture scenario may call
  `StartConnectionFinders()` or otherwise start a finder**. A real `SerialDeviceFinder` opens
  every DAQiFi VID/PID COM port on the machine. Scenarios seed `AvailableSerialDevices`
  directly instead, with fixed literal values. (Constructing a `SerialStreamingDevice` is
  inert: its `SerialPort` is constructed, never opened.)

> Note: the **WPF** harness boots the sibling `daqifi-desktop` app, which does not have these
> overrides, so it still shares the real per-user DB. Prefer running it before your first
> normal launch of the day, or against a throwaway `%LocalAppData%\DAQiFi`.

## Limitations

- **No WPF side off Windows, so no cross-platform parity comparison off Windows.**
  The macOS/Linux run produces the Avalonia half only. That half is a real regression
  baseline — capture, re-capture, compare — but it is not the WPF-vs-Avalonia diff
  this directory is named for. Producing that still requires a Windows host, and no
  amount of work on `AvaloniaCapture` changes it: `WpfCapture` targets
  `net10.0-windows` and hosts the sibling WPF app.
- Empty-state only (no device). **Connected-state** parity (e.g. does the mobile
  landscape Live Graph show the plot while streaming — issue #10) needs a real
  device capture; the mobile shell here is rendered headless at phone sizes, not
  on an actual phone (no Android system chrome, real fonts, or touch targets).
