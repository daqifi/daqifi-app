---
schemaVersion: 1
pattern: translation
swimlane: Alarm → Board
status: draft
version: 1
covers: show-alarm-output
---

# Switch an output at an alarm

A person lets an alarm switch a digital output of the board, for example a fan at 3 V, and leaves the bench. The app decides, and the board
only obeys. So when the app or the connection is gone, nobody looks after the output. This is not for a job where a failure can hurt somebody.

## Invariants

- INV-OUT-1 — An alarm switches only an output that the person chose in it. It never makes an input an output, and it leaves a pin with PWM alone.
- INV-OUT-2 — An alarm switches only while the app streams, and only for samples of this stream. Alarms of one output get their samples in the order of time, so the later one wins.
- INV-OUT-3 — The person chooses the level for the time when nobody looks: LOW, HIGH or keep. It is LOW if the person does not choose. The board gets it at STOP, always before the app ends the connection, and when the alarm or its channel goes off. It can come just before or just after the stop command, and no later sample of that stream switches the output again.
- INV-OUT-4 — When no sample comes for 5 seconds, the output gets the same level. The next sample starts the alarm again.
- INV-OUT-5 — When the connection is lost, the board keeps the last level. The app names the output that can still be on. It does not say "off" about an output that it could not reach, and a board that sends nothing counts as not reached: the app then names the output when it stops looking, or 5 seconds after the first switch that the board did not confirm, and shows its level as unknown until the board sends again. A board that is connected again in the run can have restarted and sends nothing, so its level stays unknown until it gets a level and then sends. After STOP the app asks the board for the level when no data confirmed it. Without an answer it shows the level as unknown, and after 5 seconds it names the output.
- INV-OUT-6 — The alarm says in the list what it does, or why it does not.
- INV-OUT-7 — An alarm switches an output at most two times in a second.

## Each way that it can happen

Check a change against each entry.

- **An alarm begins to look:** START, a new or changed alarm during a stream, its channel on, the first sample after a silence, the app back on the screen of an iPhone.
- **An alarm stops looking:** STOP, DISCONNECT, a quit, the alarm off, changed or deleted, its channel off, a silent stream, a lost board, an error, an iPhone that suspends the app, a crash, a board that restarts.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| An alarm gives HIGH above 3 V and switches back | The signal passes 3 V, and comes back | Give HIGH, and then LOW. |
| The output is HIGH because of an alarm | The person presses STOP or DISCONNECT, or quits | Give the chosen level before the connection ends. No later sample of that stream switches the output. |
| The output is HIGH because of an alarm | The cable comes out | Say that the output can still be HIGH. |
| The output is HIGH because of an alarm, and the board sends nothing for more than a second | The person presses STOP or DISCONNECT | Give LOW. Say that the output can still be HIGH. |
| The output is HIGH because of an alarm. Its board has no input on, so it sends nothing, and its power goes | The person presses STOP | Give LOW and ask the board for the level. Without an answer, say that the output can still be HIGH. |
| The output is HIGH because of an alarm | The app crashes, and the person starts a stream later | The board kept HIGH. The first sample of the new stream corrects it. |
| The person set the pin to input after the alarm was made | The signal passes the limit | Send nothing. Say that the pin is an input. |
| One alarm gives LOW above 3 V, another one HIGH below 2 V, on one output | Samples of both come at one time | The later sample decides. |
| Two alarms use two outputs | The person changes one alarm | The other output does not move. |
| The board restarts | The signal passes the limit | The pin is an input now. Leave it so. |

## The computer and the phone

| Difference | Intended? |
| --- | --- |
| An iPhone suspends the app about 30 seconds after the person leaves it. The output gets its chosen level just before. The computer and Android go on | Yes. iOS does not let the app go on. |

## Open Questions

- [ ] Must the board itself keep the output safe when the app is gone? Recommended: yes, later. It needs a new function in the firmware. Until then, the app says "Not for safety".
