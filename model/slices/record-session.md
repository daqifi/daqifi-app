---
schemaVersion: 1
pattern: state-change
swimlane: Experimenter → Recording
status: draft
version: 1
covers: start-recording, store-samples, show-recording, notice-silent-board, notice-board-left, notice-full-disk, show-recordings-to-end, end-cut-recording, stop-recording, show-samples-to-save, save-last-samples, show-saved-recording
---

# Record a session

A person starts a recording into the app, leaves the bench and trusts the result. One or more boards take part.
A recording is what the app keeps in its database. A **log** on the SD card of the board is not a recording. Both words come from daqifi-core.

Rules of [daqifi-core](https://github.com/daqifi/daqifi-core) that apply: STREAM-2 refuses a start on a board that works for another client,
STREAM-3 makes the channels of the board and the app agree at each start, STREAM-4 makes "started" and "stopped" facts, and STREAM-5 reports a silent stream.

## Invariants

- INV-REC-1 — The recording exists in the database before a board gets the start. If it cannot be made, no board gets the start, and a live view that runs goes on.
- INV-REC-2 — A refused start leaves the app as it was: REC is off, no empty recording stays, and the person reads the reason.
- INV-REC-3 — A recording holds the channels that the app showed as on when it started, from each board that took part.
- INV-REC-4 — While a recording runs, the app says when a board of it sends nothing, and when its samples cannot be stored.
- INV-REC-5 — One board that refuses or goes away does not end the recording of the others. The app names that board. When no board is left, the recording ends. A board that comes back does not join it again.
- INV-REC-6 — Each end of a recording keeps every complete frame that arrived before it: a stop, a lost board, a full disk, and the close of the app.
- INV-REC-7 — A stop never overtakes a start. If a board does not confirm the stop, the recording still ends, and the app says that the board can still send.
- INV-REC-8 — The app says "saved", with a count, only when the database has the samples. If it cannot confirm that, it says so. It does not say "not saved" about samples that are saved.
- INV-REC-9 — A recording that something other than the person ended says so: at that time, or at the next start of the app.
- INV-REC-10 — A recording into the app does not start on a disk that is almost full. It ends, with its samples saved, before the disk is full. A log on the card of the board does not depend on the disk of the computer.
- INV-REC-11 — Nothing deletes or changes a recording while it is written: not DELETE ALL, an update, or a second window.
- INV-REC-12 — A plan of the person can start a recording at an alarm and end it after a set time. It uses only what the person has finished to type, and it is off when the app starts. So a forgotten limit never cuts a recording.
- INV-REC-13 — When samples are missing between the start and the end, the recording keeps how many gaps it has and how long they are, and the app shows it. An older recording without that count says nothing about gaps.
- INV-REC-14 — An alarm of its own can start a recording too, if the person asked for that in the alarm. This choice stays with the alarm, also after the app starts again. It never starts a stream.
- INV-REC-15 — When the person turns REC off, no alarm turns it on again before the next START, and the app says so at the alarm. Only a change of the person ends this earlier: of the alarm, or a new plan.

## Each way that it can happen

Check a change against each entry.

- **A recording starts:** REC when nothing runs, REC during a live view, Start on the phone, an alarm during a live view.
- **A recording ends:** REC off, STOP, the end of the set time, the Stop in the Android notification, DISCONNECT, a restart of the board, a lost board, a silent board, a full disk, the last channel off on the phone, the close of the app, the shutdown of the computer, an update of the app, a crash, a phone that suspends the app.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| Two boards are connected and one refuses | The person starts | Record the other one. Name the board that is not in it, and why. |
| Board A records, and board B refused the start | A goes away before its first frame | End the recording: no board of it is left. |
| Boards A and B record, and B has sent nothing yet | A goes away | Go on with B. Name A. |
| Each board refuses | The person starts | REC is off, and Logged Data has no new entry. |
| The database refuses the new recording | The person starts from a live view | The live view goes on. Say why nothing is recorded. |
| A live view runs, and board B came back during it with its channels on | The person turns REC on | B records too. |
| A recording runs | The database refuses writes for a minute, then works | Say that samples wait. Lose none. Take the message back when all are stored. |
| A recording runs, and the database works | The board sends nothing | Name the board as silent. Do not say that samples wait. |
| A recording runs | The board goes away | Keep all complete frames. Say that the recording stopped early, and how many samples are saved. |
| A recording runs | The disk has less than 50 MB free | End the recording, save it, and say why. |
| The board writes a log to its card | The disk of the computer gets full | The log goes on. Its samples do not come to the computer. |
| The disk of the computer is full | The person starts a log on the card | Start it. |
| The plan has a length of 5 minutes | The recording reaches 5 minutes | End it as a STOP does, and save it. |
| The plan starts at an alarm, and a live view runs | The signal passes the limit | Start a recording. Say that about 0.1 seconds after the alarm are not in it, and nothing from before it. |
| An alarm started the recording, and its signal passes the limit again and again | The person turns REC off | Save the recording. The live view goes on, and REC stays off until the next START. |
| The firmware of a board is being updated | The person starts | Do not start that board, and say why. The others record. |
| The board is in standby | The person starts | Switch it on, and wait until it is on. |
| The person stops | The board does not confirm the stop | Save the recording. Say that the board can still send data. |
| The person stops, and starts again before the first one is saved | The save of the first one ends | Each recording gets its own count. |
| A recording runs | The system ends the app | Keep what is stored. At the next start, say that the recording was cut and what is saved. |
| A recording runs | The person closes the app | Ask. After a yes, save the samples and then close. |

## The computer and the phone

| Difference | Intended? |
| --- | --- |
| REC off stops the stream on the computer when REC started it. The phone goes on with the live view | Yes, the code says so on both sides. |
| The phone stops the board first and then closes the recording. The computer does it in the other order | The phone says why. The computer gives no reason. A stop on the computer leaves out the samples that are on their way. |
| The computer reports a stop that it could not send. The phone writes it only to its log and shows "Streaming stopped." | An accident. It breaks INV-REC-7. |
| At the start, the computer deletes empty recordings after a crash. The phone hides them | No harm for the person. Leave it. |

## Open Questions

- [x] Must a full disk of the computer refuse or stop a log on the card of the board? Decided by the maintainer on 2026-12-24: no. [#1581](https://github.com/daqifi/daqifi-app/pull/1581) is accepted (INV-REC-10).
- [x] Must the phone get the same disk rule as the computer (INV-REC-10)? Built as recommended, with the same limits, in [#1658](https://github.com/daqifi/daqifi-app/pull/1658).
- [ ] How soon must the app say that samples cannot be stored (INV-REC-4)? Recommended: after 10 seconds. Today it says so only after the stop. A full disk is the exception: both say that at once.
- [ ] Must a recording that was cut also carry a mark in the list (INV-REC-9)? Recommended: not now. One notice is enough, and the app shows it now.
