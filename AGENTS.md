# DAQiFi app: start here

One Avalonia app for DAQiFi Nyquist boards: one shared library and three heads (desktop, Android, iOS).
The board protocol is not here. It is in the `Daqifi.Core` package, which has its own repository,
[daqifi-core](https://github.com/daqifi/daqifi-core).

This page is the entrance. Each rule has one home: here, or in the section that a line links to.
CI fails if this page or the architecture page names a file, a section or a class that does not exist
(`.github/scripts/check_docs_map.py`).

## Where things are

To find the class for a change, use the table
[I want to change X](docs/ARCHITECTURE.md#i-want-to-change-x-start-here). The names of the folders come
from the old WPF app, and some mislead:

| Folder | What it holds |
| --- | --- |
| `Daqifi.Avalonia/Daqifi.Desktop/` | **Not only desktop.** Devices, channels, recording, database, export, settings, and view models that the phone uses too |
| `Daqifi.Avalonia/Daqifi.Desktop/View/` | The desktop UI. `Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/` holds real tabs, not prototypes |
| `Daqifi.Avalonia/Daqifi.Desktop/Loggers/` | The database, the recording, the SD card import and the desktop plots. The text log of the app is `AppLogger` |
| `Daqifi.Avalonia/Views/` | The phone UI and its view models. The tabs are in `Daqifi.Avalonia/Views/Mobile/` |
| `Daqifi.Avalonia/Services/` | What both UIs need from the platform. The heads implement the interfaces |
| `Daqifi.Avalonia.Tests/` | The unit tests, in folders that match the library |

A change of something that the user sees usually needs two places: the desktop view and the phone view.

## Build and test one part

Use the SDK that `global.json` names, and no other.

```bash
dotnet test Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj --filter "FullyQualifiedName~SdCardCsv"
```

A filter of one class takes some seconds after the build. Before you push, run all tests with
`python3 .github/scripts/run_unit_tests.py`, which takes about 3 minutes. No test needs a board. The
test doubles (UI thread, database, settings, board) and the traps are in
[Tests and their traps](docs/ARCHITECTURE.md#tests-and-their-traps). Wait with
`Daqifi.Avalonia.Tests/Eventually.cs`, not with a sleep.

## Run it without a board

- **The app:** `DAQIFI_DATA_DIR="$(mktemp -d)" dotnet run --project Daqifi.Avalonia.Desktop`. Without
  that variable the app opens [your real database](docs/ARCHITECTURE.md#settings-profiles-and-files).
- **One state of the real app, with a fake board or a filled database:** `--scripted` of
  [HeadlessBench](tools/system-test/HeadlessBench/README.md#--scripted-state--the-rows-that-need-no-board).
  `--list` shows the states.
- **Pictures of all screens, desktop and phone:** `tools/parity-audit/run.sh`
  ([how to read them](tools/parity-audit/README.md#run)).

## Rules that break things

The compiler finds none of these.

- **Samples arrive on the device thread.** Work there must be short and must not wait for the UI thread:
  [the path of a sample](docs/ARCHITECTURE.md#the-path-of-a-sample).
- **A bound collection changes only on the UI thread.** And a new view needs `x:DataType` and
  `x:CompileBindings="True"`. Without them a wrong name in a binding shows an empty control, and the
  build says nothing: [bindings and threads](docs/ARCHITECTURE.md#two-mvvm-styles).
- **An older app must be able to read the files and the database** that a newer app wrote:
  [settings, profiles and files](docs/ARCHITECTURE.md#settings-profiles-and-files).
- **A style in `Daqifi.Avalonia/Daqifi.Desktop/Resources/Shell.axaml` can have no effect in a pane.** The
  panes in `Daqifi.Avalonia/Daqifi.Desktop/View/` have their own copies with the same key, for example
  `PillButton`, and the copy wins.
- **A changed pixel fails CI.** Record the new picture hash on Apple silicon, after a merge of `main`:
  [baselines](tools/parity-audit/README.md#baselines).
- **A changed package needs its lock files in the same commit**:
  [lock files](CONTRIBUTING.md#lock-files-are-a-gate-not-a-cache).
- **Before you write code around a fault of Core**, look at
  [workarounds for Core](docs/ARCHITECTURE.md#workarounds-for-core). Correct the fault in Core if you can.

## Do not touch

- `third_party/oxyplot-avalonia/`: [vendored](third_party/oxyplot-avalonia/VENDORED.md).
- A migration in `Daqifi.Avalonia/Daqifi.Desktop/Migrations/` that is on `main`. Add a new one.
- A `packages.lock.json` by hand. A restore writes it.
- `Daqifi.Avalonia.Android/startup.aotprofile`: [a tool writes it](tools/android-startup-profile/README.md).

## Work with git

- `git fetch`, then make a branch from `origin/main`. Every change goes through a pull request.
- Do not use `git stash`. All worktrees of a clone share one stash. Make a commit instead.
- Before you change a large file, look for an open pull request that changes it too.
- This repository is public. Start the pull request with what the user saw, then say how you corrected
  it and how you tested it. What the change needs from you: [CONTRIBUTING.md](CONTRIBUTING.md).
