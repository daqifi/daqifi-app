---
schemaVersion: 1
pattern: state-change
swimlane: Experimenter → Board
status: draft
version: 1
covers: show-connection, notice-lost-connection, show-boards-to-get-back, get-board-back
---

# Connect a board, and get it back

A person chooses a board, and the app prepares it for use. Later the connection can be lost.
The board has one stream and one set of channels for all programs. A stop from any of them ends the work of all.

These rules say what the person sees and what the app may do. The rules about the board belong to [daqifi-core](https://github.com/daqifi/daqifi-core)
and are not repeated here: STREAM-1 (never end the work of another client unless the user asked), RECON-1 (the person wins over the automatic
reconnect), RECON-2 (what a reconnect restores), RECON-3 (a reconnect does not end a log)
and RECON-5 (a reconnect does not configure another board).

## Invariants

- INV-CON-1 — If another client uses the board, or the board records to its SD card, a connect changes nothing until the person takes over. The question says what will end, and offers "Take over" and "Cancel". No answer is a Cancel.
- INV-CON-2 — A connect that no person asked for (a hidden reconnect, a cable that comes back) never asks and never takes over. It gives up and says why.
- INV-CON-3 — A connect to a board that this app has already sends no command that changes the board.
- INV-CON-4 — A connect that fails or is refused leaves the connections that the app had before.
- INV-CON-5 — A refusal names its cause and one next step. The cause is one of: another program holds the port, another client holds the WiFi connection, the board is at work, no answer, or a different board. The two user interfaces name the same cause.
- INV-CON-6 — The app sends settings only to the board that the person chose. The serial number decides, when it is known.
- INV-CON-7 — The app shows a board as connected only while the link exists. It reports a loss one time, with the cause. A disconnect that the person asked for is not a loss.
- INV-CON-8 — A board that comes back gets its channels, rate and names again. It never starts a stream or a recording by itself.
- INV-CON-9 — After a connect, the app shows the level that the board gives to each output, and the connect changes none. If the board does not say it clearly, the app says that the level is unknown until the person chooses one.

## Each way that it can happen

Check a change against each entry.

- **A board comes back:** the person connects, the hidden WiFi reconnect, a USB cable that comes back, the end of a firmware update, a restart.
- **A connection ends:** DISCONNECT, a pulled cable, lost WiFi, a stream that goes silent, a board that restarts or loses its power, a firmware update, a change to another connection, the close of the app.
- **A command changes a board that another client can use:** connect, reconnect, REBOOT, UPDATE, a start, an SD card action.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board is idle | The person connects | Connect. Ask nothing. |
| The board streams to another client over WiFi | The person connects by USB | Send no stop. Ask: "Another program gets data from this board now. If you take over, its stream or recording ends." |
| The board records to its SD card, with or without a connected program | The person connects | Send no stop. Ask: "This board is recording to its SD card. If you take over, that recording ends." |
| Board B is in use by another program | The person starts a profile that connects B | Ask for B, as for a CONNECT. |
| Boards A and B are in use by another program | The person connects both | Ask one time for each board. Cancel leaves out only that board. |
| The person was asked | The answer is Cancel, or the question closes | The board goes on. The app holds no connection to it, and shows no error. |
| The person was asked, and waits 10 minutes | The answer is Take over | Ask the board again. If its use is the one that the question named, stop it and connect. If it is another use, ask again. |
| The board gives no clear answer | The person connects | Send no stop, and do not connect. Say that the board did not answer, and to try again. |
| The firmware is older than 3.5.0 and cannot say who uses the board | The person connects | Connect as before. Without that, nobody could update this board. |
| The board still streams to the link that this app opened, after a crash | The person connects | It is our own old stream. Stop it and connect. Ask nothing. |
| An idle app lost its WiFi link, and a recording of another client began | The hidden reconnect finds the board | Send no stop. Report the loss and the reason. |
| The app lost its link | An automatic reconnect gets no clear answer from the board | Send no stop. Only this attempt fails, and a later one can connect. |
| The app started a log on the card, and the cable came out | The cable comes back | Do not end the log. Say that the board still records, and let the person connect. |
| A board is connected by USB and records | The person types its WiFi address | Say that the board is connected already. The recording goes on. |
| Board A is connected | The person chooses to connect A by WiFi in its place, and that fails | A stays connected by USB. |
| Board A streams or records | The person connects A another way | The run goes on. Say that it is connected already, and to press STOP before a change. |
| The person chose board A in the list, and board B is on that USB port now | The person connects | Send B only questions. Say that a different board is on the port. |
| Another program has the USB port open | The person connects | Name that program, if the system tells. Send nothing. |
| The person presses DISCONNECT | The link closes | Show no loss. |
| The app closed while an output was HIGH | The person connects | Show HIGH, and send nothing to the output. |

## The computer and the phone

| Difference | Intended? |
| --- | --- |
| A new board starts with no channel on the computer, and with all analog inputs on the phone | Yes, the code says why (`ConnectDefault`). |
| After a silence of a stream, the phone gives up earlier than the computer | Yes, the code says why. |
| The computer connects a USB board again when its cable comes back. The phone does not | Not known: the documents state it and give no reason. |
| When nothing answers at the WiFi address, both say to check the network, and the list on the computer also says that another app can hold the board. A board that refuses the connection, or accepts and closes at once, gets the same words on both | An accident. It breaks INV-CON-5. |
| To change a WiFi connection to another address of the same board, the computer closes the old one first, and the phone closes it last | An accident. The computer breaks INV-CON-4. |

## Open Questions

- [x] What does CONNECT do when another program records on the board already? Decided by the maintainer on 2026-12-24: it asks "Take over / Cancel". Taking over does what CONNECT does today. An automatic reconnect never asks and never takes over (INV-CON-1, INV-CON-2). "Connect and only watch" is not possible today: firmware 3.10.0 refuses the status query of a connect while it streams.
- [x] Must CONNECT ask the same question when the board records to its SD card? Decided by the maintainer on 2026-12-24: yes, also when no program is connected (INV-CON-1).
- [x] When the cable of a board that logs to its card comes back (INV-CON-2): leave it alone and show it as busy? Follows from the decisions above, and built so in [#1628](https://github.com/daqifi/daqifi-app/pull/1628): the app does not end the log, and the notice says to connect later.
- [ ] Must a phone connect a USB board again when its cable comes back? Recommended: no, until a user asks for it. Write down that it is intended.
