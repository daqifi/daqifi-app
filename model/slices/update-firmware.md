---
schemaVersion: 1
pattern: state-change
swimlane: Experimenter → Board
status: draft
version: 1
covers: show-update-result
---

# Update the firmware of a board

The app offers newer firmware, and the person installs it over USB. For about a minute the board has no complete firmware, and nobody can stop that safely
half-way. The update can also erase settings that the person made. Only the computer does this. The phone does not update boards.

What happens on the board belongs to [daqifi-core](https://github.com/daqifi/daqifi-core), in the document `update-firmware.md` there: which board is erased, the check of the file, and the state after a failure.
The rules here say what the person decides and reads.

## Invariants

- INV-UPD-1 — The app writes nothing before the person said yes to a question that names the board, both versions, and what the update can erase. It then writes exactly the version of the question.
- INV-UPD-2 — The app writes only firmware that is made for this kind of board, and only to the board of the question. If one of them changes before the write, it writes nothing.
- INV-UPD-3 — An update does not end the stream or log of another program. For a stream of this app, and when the board does not say who uses it, the app asks first.
- INV-UPD-4 — An update, a recording and work on the SD card do not run together on one board. The one that comes second is refused with the reason. Other boards go on.
- INV-UPD-5 — Each end of an update says what is on the board now, and names one next step. A failure of the WiFi module does not hide that the main firmware is installed.
- INV-UPD-6 — After a success, the app names the version that the board reported after its restart. If the board did not report one, the app says that the version is unknown.
- INV-UPD-7 — After an update, the app says which settings were erased: WiFi, calibration, name. If it cannot know, it says that they can be erased. A calibration that it restored is named as restored.
- INV-UPD-8 — A quit asks while an update runs. After a yes, the app ends the update in order before it closes, up to a limit of time.

The calibration is saved before the update and restored after it: [save-calibration](save-calibration.md). The app does not bring back the other settings.

## Each way that it can happen

Check a change against each entry.

- **An update starts:** UPDATE with the newest release, a firmware file from the disk, a board in firmware mode in the connection window, FLASH WIFI.
- **An update ends:** success, a failure before the erase, a failure after it, a cancel, a pulled cable, a board that does not come back, a WiFi step that is skipped or fails, a quit.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A newer release exists | The person presses UPDATE | Ask, with the board, both versions and the risk for the settings. |
| The question is open | The person selects another board, or the board leaves | Write nothing. |
| The release cannot be found | The person presses UPDATE | Do not ask and do not write. Say that the release was not found. |
| Another program streams from the board | The person says yes to the update | Do not start. Say that the board is in use. |
| The board does not say who uses it | The person says yes to the update | Ask again, and name the risk. A board that hangs can need the update. |
| IMPORT ALL runs | The person presses UPDATE | Refuse, and say to wait or to cancel the import. |
| The package downloads | The person presses REC | That board does not record, and the app says why. The others do. |
| The old firmware is erased | The person cancels | Say that the board has no firmware now, and where to install it again. |
| The new firmware is installed | The board does not come back | Say that the firmware is installed, and to unplug and plug in the board. |
| The main firmware is installed | The WiFi step fails | Say both. |
| The computer has no tool for the WiFi module | The module is out of date | Update the main firmware. Say that the WiFi module needs a Windows computer. |
| The update erased the WiFi settings and the calibration | It ends | Name both, say if the calibration is restored, and offer to open the WiFi settings. |

## The computer and the phone

| Difference | Intended? |
| --- | --- |
| Only the computer updates firmware | Yes. The phone has no part for it. |

## Open Questions

- [ ] Must the app show that a success is not complete when the board does not report its version (INV-UPD-6)? Recommended: keep "has new firmware, version unknown", and add the next step: connect the board again and look at its version.
