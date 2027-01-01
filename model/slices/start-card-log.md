---
schemaVersion: 1
pattern: state-change
swimlane: Experimenter → Board
status: draft
version: 1
covers: show-card-log, notice-card-log-ended, stop-card-log, show-card-log-result
---

# Log to the SD card

A person lets the board record alone, to its own card, often for days and with no computer. The app starts the log, and perhaps stops it.
Between the two, nobody watches. So the app must be exact about two things: if the log runs, and what is on the card at the end.

Rules of [daqifi-core](https://github.com/daqifi/daqifi-core) that apply: LOG-1 (a start never writes over another log), LOG-2 (a file operation never ends a log), LOG-4 ("started" and
"ended" come from the board) and RECON-3 (a reconnect does not end a log). How the log comes into the app is in [import-log.md](import-log.md).

## Invariants

- INV-SD-1 — The app shows a log as running only after the board accepted the start. A refused start names the board, and the reason when the board gives one.
- INV-SD-2 — After a stop, the app says "stopped" only when the board has confirmed the end. It never says "saved", because the board does not report that.
- INV-SD-3 — When the app can know that the log on the card is shorter than the run, or has holes, it says so after the stop, with how much at most is there.
- INV-SD-4 — The log does not hold the names, scales and colors of the channels. The app keeps them as they were at the start, and the import uses those.
- INV-SD-5 — A log does not need the app. A lost link and a full disk of the computer do not end it, and the app says that the board can still record and where the log is. A disconnect ends it only after the person says so.
- INV-SD-6 — While a board logs, the app does nothing to that board that ends the log or changes its settings, unless the person stops the log first. A quit asks.
- INV-SD-7 — The app calls a list of the card complete only when the board does. It calls a log deleted only when the board confirms it.
- INV-SD-8 — The app offers a log only where it can start one, over USB. When it leaves this mode by itself, it says so and names the board.

## Each way that it can happen

Check a change against each entry.

- **A log starts:** REC in the mode "Log to Device", Start on the phone in that mode, a board that joins, the second try after standby.
- **A log ends:** REC off, STOP, a quit after a yes, a full or removed card, a board without power, the connect of another program, an update after a yes.
- **The app stops watching, and the log goes on:** a pulled cable, DISCONNECT with the answer "Keep recording", a crash of the app, a computer that sleeps.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The card is in the board | The person starts a log | Say that the board logs, with its channels and rate. |
| There is no card, or it is full | The person starts a log | The board refuses. Say so and name the board. REC is off. |
| The format of the card is not FAT32 | The person starts a log | Say that the format is a possible reason, and to look at the card in a computer before formatting it. |
| The board was in standby | It refuses the first start | Try one more time, and say so. If the person leaves in that time, do not try. |
| The board logs | The person presses STOP | Say "Stopping", and "stopped" with the time after the board confirms. Say where the log is. |
| The board logs | The card gets full, and hours later the person stops | Say that the log ended before the stop, and how much it holds at most. |
| The board lost bytes on the way to the card, and the log ran on | The person stops | Say that a part is missing, and how much. |
| Another program used the board during the log | The person stops | Say that the log can be shorter than the run. Do not name a length. |
| The board does not answer after the stop | The person stops | Say that the end is not confirmed, and where to check. |
| The board logs | The cable comes out | Say that the board can still record, and where the log is. Do not call it lost. |
| The board logs | The person presses DISCONNECT | Ask: keep recording, stop and disconnect, or cancel. Say that a board with no power of its own stops when it is unplugged. |
| The board logs | The person quits the app | Ask. After a yes, stop the log. |
| The board logs, and its cable came back | The person connects | The app asks before it ends the log: INV-CON-1. |
| A damaged entry is on the card | The person opens the list | Show the logs that arrived. Say that the list is not complete and that the card may be damaged. |

## The computer and the phone

| Difference | Intended? |
| --- | --- |
| The computer can start logs on several boards. The phone has one board | Yes. |
| The phone needs Android for the USB cable. An iPhone cannot start a log | Yes: iOS gives the app no USB. |

## Open Questions

- [x] Must the app switch the WiFi of the board off during a log, because the log loses data while the WiFi module is on? Decided by the maintainer on 2026-12-29: no. Change nothing, and wait for the firmware ([firmware#1657](https://github.com/daqifi/daqifi-nyquist-firmware/issues/1657)).
- [x] Must the app read after the stop how many bytes did not reach the card, and warn (INV-SD-3)? Built as recommended: yes. The board counts them, Core can read them, and this is the only sign of the fault above.
- [x] What does DISCONNECT do during a log? It ended the log and said nothing. Built: it asks, and the person can keep the log on, stop it or cancel.
