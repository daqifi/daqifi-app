# Intent

What the DAQiFi app is for, and the words that its rules use. The rules are in [model/](../model/README.md). The structure of the code
is in [ARCHITECTURE.md](ARCHITECTURE.md).

Status: proposal. Only the maintainer approves it.

## The problem

An experimenter has sensors on a DAQiFi board and wants numbers that they can trust, without writing code. The board can work alone for
days, and the experimenter is often not there. When they come back, the app must have the data, or say what is missing and why.

## Promises

1. **The data is what happened.** A stored reading has the right channel, unit and time. The app never guesses one without saying so.
2. **The app does not claim more than it knows.** "Saved", "complete", "connected" and "stopped" are facts that the app checked.
3. **No work ends in silence.** If something ends a recording, a log or a stream, the person reads what ended it and what is safe.
4. **The board is shared.** Another program can use the same board. The app does not end the work of that program without a yes from the person.
5. **One promise on each device.** The computer and the phone can look different. They do not keep different promises.

## Who acts

| Actor | What it does |
| --- | --- |
| Experimenter | Connects, records, looks at the result and exports it. Uses a computer, a phone, or both. |
| Board | Has one stream and one set of channels for all programs. Can write a log to its SD card with no program connected. |
| Other client | Another program on the same board: this app on another device, a script, or the MCP server. |
| Assistant | The AI assistant that the experimenter chose. It works in the running app, asks for what it wants, and the app asks the experimenter. |
| The app, alone | Connects again after a drop, stops at a full disk, and saves when it closes. Nobody is there to answer a question. |
| Operating system | Can suspend or end the app at any time, mainly on a phone. |

## Words

[daqifi-core](https://github.com/daqifi/daqifi-core) owns the words for the board, and this app uses them with the same meaning: board, program,
other client, connection, stream, live stream, log and stream owner. Their definitions are in `docs/intent.md` of that repository
([daqifi-core#1383](https://github.com/daqifi/daqifi-core/pull/1383)).

The app adds these words:

| Word | Meaning | Not this |
| --- | --- | --- |
| Recording | Samples that the app stores in its own database. The code calls it a logging session. | A **log**, which the board writes to its SD card. |
| Live view | A live stream that the app draws and does not store. The code calls it a preview. | A recording. |
| Import | Copies a log, or a file from the disk, into the database as a new session. | It never moves or deletes the source. |
| Access | The permission for an assistant to connect to the running app. The experimenter turns it on and off. | A connection to a board. |
| Session | One row in Logged Data. It comes from a recording or from an import. | A connection. |
