---
schemaVersion: 1
pattern: translation
swimlane: Update Run → Board
status: draft
version: 1
covers: show-calibration-to-restore, restore-calibration, show-calibration-result
---

# Keep the calibration through a firmware update

Some boards lose their calibration in an update, also the one from the factory. Nothing on the board shows that: it goes on and gives wrong values. To measure
the calibration again takes instruments that most people do not have. So the app saves it before the update and restores it afterwards.

How the values are read, written and checked on the board belongs to [daqifi-core](https://github.com/daqifi/daqifi-core). The update itself is in [update-firmware](update-firmware.md).

## Invariants

- INV-CAL-1 — Before an update erases anything, the calibration of the board is in a file. If the app cannot read or save it, the app says what can be lost and asks. Without a yes, it writes no firmware.
- INV-CAL-2 — "The board has no calibration" and "the app could not read it" are different. The app never treats the second as the first.
- INV-CAL-3 — The app writes only values that it read from the same board. A file of another board is not used.
- INV-CAL-4 — A calibration that is on the board is never written over, also when it differs from the file.
- INV-CAL-5 — The file stays until the board has its calibration again. A failure, a cancel after the erase, a close of the app or a second update does not lose it. When the board has another calibration, the file is put aside and not deleted.
- INV-CAL-6 — While a calibration waits in a file, the app offers to restore it: after the update that failed to do it, and each time that this board connects.
- INV-CAL-7 — The app says "restored" only after the board gave back the same values. After a failure it says not to use the readings, and how to try again. If the board kept its calibration, the app says nothing.

## Each way that it can happen

Check a change against each entry.

- **The board has:** a factory calibration, one of the person, both, none, or values that cannot be read.
- **After the update:** all is erased, one of the two is erased, nothing is erased, another calibration is there, the board does not come back.
- **The restore starts:** at the end of the update, from the notification after a failure, from the notification at a later connect.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board has a calibration | The person says yes to the update | Save it to the file. Then write the firmware. |
| The board has none | The person says yes to the update | Update, make no file, and say nothing about it. |
| The board does not answer when it is asked for its calibration | The person says yes to the update | Ask again, and name what can be lost. |
| The update erased the calibration | The board is back | Restore it, compare it, remove the file, and say it. |
| The update kept the calibration | The board is back | Remove the file. Say nothing. |
| The board has another calibration after the update | The board is back | Change nothing on the board. Put the file aside, and say it. |
| The calibration is erased | The restore fails | Keep the file. Say not to use the readings. Offer to try again. |
| The calibration is erased | The app closes, and the board connects later | Offer to restore it. |
| A calibration waits in the file | The person updates again, and the board has none now | Keep the file of the first update, and restore from it. |
| The person cancels before the erase | The update ends | Remove the file. The board has its calibration. |
| The file has the serial number of another board | An update or a restore starts | Do not use it. Put it aside. |

## The computer and the phone

| Difference | Intended? |
| --- | --- |
| Only the computer saves and restores | Yes. The phone does not update boards. |
| A board that lost its calibration in an update on the computer gets no notice on the phone | Not known. See the questions. |

## Open Questions

- [ ] A board that is already in firmware mode cannot say its calibration. Must the app name that risk before it writes? Recommended: yes, one sentence in the connection window.
- [ ] Must the phone warn that a board was erased and not restored? Recommended: no. The file is on the computer, so the phone cannot know.
- [ ] Must the app also restore the name and the WiFi settings? Recommended: the name, later. The board never gives its WiFi password, so the WiFi settings cannot come back complete.
