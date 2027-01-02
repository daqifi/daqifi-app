# Pictures of every screen

`AvaloniaCapture` boots the **real** app headless (Skia, no display), drives its view models, and
writes a PNG of each screen: `desktop-*.png`, `mobile-{portrait,landscape}-*.png`, `devicelogs-*.png`
and `dialog-*.png` in `<out>/avalonia`. `run.sh` then checks that two captures are the same byte for
byte, and that they match the [committed hashes](#baselines). CI does both on macOS.

`pixdiff.py` shows what changed between two capture sets (it needs Pillow).

The directory has its name from the audit that compared this app with the WPF app that it replaced.
That comparison is done, and its tools are gone.

It renders **without a device connected** (empty states), driving the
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

- A .NET 10 SDK that satisfies the repo's `global.json` (pinned, `rollForward:
  disable`). `run.sh` uses `dotnet` from `PATH`; if that one cannot satisfy the
  pin, point it at one that can: `DOTNET=~/.dotnet/dotnet ./run.sh`.

## Run

```bash
# in this directory
./run.sh                # writes to ./out/avalonia (gitignored)
./run.sh /some/out/dir  # or a custom out dir

# prove the capture is deterministic on this host BEFORE trusting any comparison
./run.sh --determinism /some/out/dir                       # 5 runs
DETERMINISM_RUNS=10 ./run.sh --determinism /some/out/dir    # more, if you are chasing a flake
PARITY_SCREENS_ONLY=1 ./run.sh --determinism /some/out/dir  # no layout checks: 18 s a run, not 245 s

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
15 s a run.

To run the harness directly:

```bash
dotnet run --project AvaloniaCapture/AvaloniaCapture.csproj -c Release -- /path/to/out/avalonia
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

The recorded pictures come from macOS on Apple silicon with the SDK that `global.json` names. The reason
for each change of a hash is in the git history: `git log -p tools/parity-audit/baselines/`.

### Record a changed picture

1. Merge `main` into the branch first. A hash records a picture of the whole tree, not of a change. When two
   pull requests change the same screen, the one that merges second must capture it again. Git shows no
   conflict for that, and the checks of an old branch stay green.
2. Run `./run.sh --determinism` until it passes on that host. A baseline from a host that races its own
   animations keeps one arbitrary frame as the truth.
3. Compare the new pictures with a capture of `main`. Only the screens that you meant to change may differ.
   A new version number changes the settings drawer on the desktop and the phone screens that show the
   version.
4. Put the new hashes (`shasum -a 256 *.png` in the capture directory) into the manifest, in the same commit
   as the change of the UI. Change only the lines of those screens.
5. Say in the pull request which screens changed, why, and on which macOS and SDK you recorded them.

Do not commit the pictures. They can be made again from any commit.

No Mac at hand? When the baseline check of a pull request fails, its macOS job keeps the captures as the
artifact `parity-determinism-macos`, and its log ends with the new lines for the manifest. Those hashes are
as good as those of a Mac on a desk. Look at the pictures before you take a line that you did not expect.

### When the check fails

A mismatch is a question, not an answer. In order of likelihood it means:

- a change of the UI whose commit did not record the picture again,
- a real fault in the UI,
- a new `macos-latest` image. The baseline step prints the macOS build and the image version on every run,
  also on a green one, so compare a red run with the last green one,
- a race in the capture, if the failure does not come back. Five samples miss a 50/50 flip about 6% of the
  time. Open a ticket for it. Do not only run it again (#179, #201).

The same bytes come from every Apple silicon Mac that was tried, on several builds of macOS (#188). The
render is Skia in software, with an embedded Inter font and HarfBuzz, all from pinned packages, so little of
the host reaches a pixel. An Intel Mac, Linux or Windows gives other bytes and needs a manifest of its own.

## Checks that save no picture

The mobile phase also runs these checks. They fail the run, but no manifest lists them.

`ip-row-holds-still` (#783) fails the run when the IP box moves between the idle, scanning, no-device
and connect-error status texts.

`rate-notice-while-streaming` (#980) runs before it, after `rate-row-follows-text-size`, and puts the Stream screen in a recording stream with the
lowered-rate notice set, 10000 Hz on the picker and 16 plotted series, at 640x330, 642x334,
820x360, 874x402 and 384x800 with 1.0x text, and at 640x368, 820x360, 874x402 and 384x800 with
1.3x text (the largest `FontScale`). It fails the run unless the notice, Stop and DISCONNECT are
all on screen and the plot keeps a trace area (`LivePlot.TracesHeight`) of at least 1 px. In
landscape it also fails when the notice takes more than one line, or when the ellipsis trims
"Limited to 3518 Hz". A landscape stream hides the status line, so the notice is in the rate row,
in the place of the "Stop recording" hint. Before the side legend (#982), a notice on a line of its
own took all the trace height at 640x330, and a notice that wrapped took it at 640x368 with 1.3x
text.

`recording-notice-fits` shows the notice of low storage together with a channel whose scale expression
the app refuses, during a recording, on two phone sizes in portrait and in landscape, at text 1.0 and
1.3. The drawn text must name both, and a tap on it must show the full text with all channels inside
the window. The notice of a recording that the database does not take must show since when.

`restored-inputs-notice` shows the notice that the inputs of an earlier run of the app are on again, for
two boards, on the desktop at 1440x900 and at the smallest window, and on the phone in portrait and in
landscape at text 1.0 and 1.3. The text and both buttons must be whole, and START CLEAN must close it.

`livegraph-notice-wraps` shows the desktop notices for a silent board and for a second start of an SD card
log, with a long device name, at 1440x900 and at the smallest window. The whole text must be inside its box.

`small-window-controls` (#1302) poses a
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
(#1217). The first opens Logged Data → DEVICE LOGS with no device, and
fails the run when the device picker shows. Both fail the run when the pane shows no shared empty
state with a "Scan for devices" button, or when that button does not show Live Graph and start a
scan. The checks stay offline: before the press they put a WiFi finder that opens no socket in the
shell's finder seam, and no mDNS finder, and they stop the scan again. They run after the last mobile capture because they leave the
Storage pane on DEVICE LOGS.

`busy-overlay-in-view` (#1327) runs in landscape. It poses a share at 72% and then a delete over six rows of the phone Logged Data view, in the full shell
at sizes from 384x800 down to 220x220 (the smallest window of Android), with 1.0x and 1.3x text. It
fails the run when the bar, the text or Cancel is not whole on an opaque card inside the pane. For the
share it also fails when the text has no percentage, when the bar is not filled to 72%, or when Cancel
is less than 44 px high in a pane that has the height for it. For the delete it also fails when Cancel
shows or when the bar does not move.

`busy-cover-blocks-input` (#1404) raises each busy cover of the two heads over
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

## Implementation notes / gotchas

These cost real time to discover — leaving them here:

- **`IClassicDesktopStyleApplicationLifetime` is not user-implementable** (Avalonia
  seals it with an internal member). Use the real `ClassicDesktopStyleApplicationLifetime`
  from `Avalonia.Desktop` and `SetupWithLifetime(...)` — windowing stays headless as
  long as you never call `UsePlatformDetect`.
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

## Side effects (the harness boots the REAL app)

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

## Limitations

- Empty-state only (no device). **Connected-state** parity (e.g. does the mobile
  landscape Live Graph show the plot while streaming — issue #10) needs a real
  device capture; the mobile shell here is rendered headless at phone sizes, not
  on an actual phone (no Android system chrome, real fonts, or touch targets).
