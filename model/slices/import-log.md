---
schemaVersion: 1
pattern: state-change
swimlane: Experimenter → Recording
status: draft
version: 1
covers: show-import-result
---

# Import a log from the SD card

The board recorded alone, often for days. The log on its card can be the only copy. The person brings it into the app, and then may erase the card.
So a wrong "complete" is the worst answer that this workflow can give.

Two rules of [daqifi-core](https://github.com/daqifi/daqifi-core) apply: LOG-2 (a file operation never ends a log that runs) and LOG-3 (a download is complete, or it fails).

## Invariants

- INV-IMP-1 — An import never changes or deletes the log on the card.
- INV-IMP-2 — An imported reading has the channel, name, scale, unit and time of its recording. If the app does not know one of them, it stores the plain fact (`AI5`, volts or raw counts) and says so. It never uses the settings that the app has now.
- INV-IMP-3 — The app says "complete" only if the app now has each reading of the log. Each other result says what is missing: a part, nothing, or no import.
- INV-IMP-4 — A part that stays in the app is in the list at once and has a mark. The mark stays until the person deletes the part or a complete import replaces it.
- INV-IMP-5 — A cancel leaves nothing of that log in the app, and keeps the logs that were done before it. If the app cannot remove the part, it says so.
- INV-IMP-6 — An import never changes another recording. A second import of the same log loses nothing.
- INV-IMP-7 — An import and an action that replaces or closes the database do not run together: DELETE ALL, an update of the app, and quit. The one that comes second waits, asks or refuses.
- INV-IMP-8 — IMPORT ALL goes on after a fault of one log. It stops when the board, the card or the storage of the app is the cause. It names each log that is not in the app.
- INV-IMP-9 — Before the app deletes a log from the card, it says if that log is in the app: complete, in part, or not.
- INV-IMP-10 — The logs of one split recording become one recording, and each reading has the time that the clock of the board gives it. The app joins logs only when it has each one between them, and only when they are of one board. A log that it cannot join stays on the list, and the app names it.

## Each way that it can happen

Check a change against each entry.

- **An import starts:** one log, IMPORT ALL, a log file from the disk, a CSV export of this app from the disk.
- **An import ends:** each reading stored, rows left out, no readings, a cancel, a lost board, a damaged file, a file of another board, a full disk or a database fault, the close or the end of the app.
- **A session goes away while an import writes it:** DELETE ALL, the delete of one session, a second window.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The log is whole | The person imports it | Say complete, with the number of samples and channels. The log stays on the card. |
| The last row is cut | The person imports it | Import the rest. Say that a part is missing. Mark the session. |
| The log has no readings | The person imports it | Add nothing. Say that the log is empty. Do not say complete. |
| A part of the log is stored | The parser stops at a damaged row | Say that the import failed, and how much is saved. Show the marked part at once. |
| The samples are stored | The database cannot close the import | Say that the import is not finished. Do not say complete. |
| IMPORT ALL has three logs | The person cancels at the second | Keep the first. Leave nothing of the second. |
| The channel AI5 had the name "Pump" at the start of the log, and has the name "Fan" now | The person imports it | The session has "Pump". |
| Another computer started the log, so its names are not known | The person imports it | Use the plain channel names. Say that names and scales are not known. |
| The board split one recording into three logs | The person imports the first one, or IMPORT ALL | Make one session of the three. Say that some seconds between two logs can be missing. Show all three as imported. |
| The board split one recording into three logs | The person imports the second one | Import only that one, and name its part. Name the first one, which brings all three. Do not say complete. |
| The board split one recording into three logs, and the first or the second one is empty | The person imports the first one | Make one session of the logs with data. The start is the time in the name of the first one. |
| The board split one recording into three logs, and cannot send the second one | The person imports the first one | Import the first one. Name the two others, and say why the second one did not come. Do not say complete. |
| The second of three logs is not on the card any more | The person imports the first one | Import the first one alone, and name the third. Nothing says when the third began. |
| The app already has the first of three logs | The person starts IMPORT ALL | Import the two others, each on its own. Do not import the first one again. |
| The app has an incomplete import of the log | A new import is complete | Remove the incomplete one, and say so. |
| The app has all of some logs on the card, and a part of another | The person starts IMPORT ALL again | Leave them out. Say how many are complete, and name the one that is only a part, with "keep the original file". |
| The log has no date in its name | The person imports it | Say that the start time is the time of the import. |
| The disk of the computer gets full at log 3 of 40 | IMPORT ALL runs | Stop. Say why, and that 38 logs are not in the app. |
| An import runs | The person quits the app | Ask. After a yes, the part that stays has its mark at the next start. |
| The app has a part of the log only | The person deletes the log from the card | Say that the app has only a part. |

## The computer and the phone

| Difference | Intended? |
| --- | --- |
| The computer also imports a file from its disk. The phone does not | Not known: no text gives a reason. |
| The computer shows the result in a window, and the phone in the page | Yes, the code says why. |
| The computer does not join the logs of a split recording when they are files on its disk | Not known: the person picks one file, and the app does not look for others beside it. |
| DELETE ALL replaces the database file on the computer, and deletes rows on the phone | Yes, the code says why. INV-IMP-7 is the same for both. |

## Open Questions

- [x] What is the title for a log with no readings, and for an IMPORT ALL that imported nothing? Built in [#1726](https://github.com/daqifi/daqifi-app/pull/1726) and before: "Nothing to Import" and "No Files Imported". "Import Complete" means that the app has all of each file.
- [ ] Must a session with left-out rows keep a mark (INV-IMP-4)? Recommended, and built so: yes. The session shows "PARTIAL IMPORT", and its exports say that data was left out.
- [ ] Is one import of the first log the right way to get a split recording as one (INV-IMP-10)? Recommended, and built so: yes. The import of a later log alone stays, for a recording whose first log is damaged.
- [ ] The counter of the board begins again after 102 s. A pause between two logs that is longer comes out too short, and no log shows it. Is the word of the clock enough? Recommended: yes. The pauses seen on boards were 0 to 6 s.
- [x] Must a quit ask while an import runs (INV-IMP-7)? Built as recommended, in [#1823](https://github.com/daqifi/daqifi-app/pull/1823): yes, as for a recording.
