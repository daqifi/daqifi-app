---
schemaVersion: 1
pattern: state-change
swimlane: Assistant → App
status: draft
version: 1
covers: show-assistant, ask-for-work, show-assistant-question, answer-assistant, show-allowed-work, do-assistant-work, show-work-result, stop-assistant, show-assistant-end
---

# Let an assistant work in the app

A person asks their own AI assistant, for example Claude, for a test in plain words: "Record the 3.3 V rail for 30 seconds, switch the load on
after 10, and tell me if it stays between 3.2 and 3.4 V." The assistant works in the running app, the person sees each step there, and the
assistant explains the result from the recording.

The assistant is a program that the person chose. It can misunderstand, and text from elsewhere can mislead it. So the app decides what it may
do, and the app asks the person, not the assistant. The MCP server of [daqifi-core](https://github.com/daqifi/daqifi-core) is for a board
without the app. Tools that do the same thing have the same name in both.

## Invariants

- INV-AI-1 — No assistant can connect until the person turns this on in the settings of the app. It is off at first.
- INV-AI-2 — Only a program of the same user on the same computer can connect. The app opens no port in the network. The app has no model and no account, and sends nothing to an assistant that did not ask.
- INV-AI-3 — While an assistant is connected, each page of the app shows its name, what it does now, and STOP. When the assistant is gone and a test that it started still runs, they stay until the test ends.
- INV-AI-4 — STOP works at once and without a question. It ends the connection, ends what the assistant started, puts the outputs that it switched to their level for the end, and turns the access off until the person turns it on again. A recording of the person goes on. What was recorded is saved.
- INV-AI-5 — The app asks the person before an assistant switches an output, deletes something, replaces something that the person made, or ends a recording that the person started. The question has the board and the channel, the level, the time or the name that it is about. No answer is a no.
- INV-AI-6 — An assistant cannot update firmware or change network settings. It can open that page, and the person does the rest.
- INV-AI-7 — A yes is for the work in the question, one time. A test with several steps has one question, which shows each step. The app does no step that the question did not show. It is for the board that was connected when the app asked: with another board in its place nothing starts.
- INV-AI-8 — An assistant reads the recordings and never changes the samples. What it reads has the unit, the gaps, and if the recording is complete.
- INV-AI-9 — The app decides if a test passes, with the rules of its own test report, and the person sees the same result in the app. A limit that could not be checked, or a test that ended early, is "incomplete", which is not a pass. The recording keeps that its test ended early, so the person sees the same when they open it later. The assistant also hears where samples are missing.
- INV-AI-10 — The assistant hears what happened and not what it asked for: done, declined, stopped by the person, still running, or failed with the reason. When an output could not be reached, the app says to both that it can still be on.
- INV-AI-11 — The app keeps its own rules for an assistant too: INV-REC-1 to 13 and INV-OUT-1 hold for what it starts.
- INV-AI-12 — A command that the app sent is no proof. An output has a level when its board says so, in the stream or as the answer to a question. A level that the board measured before the command does not count, however late it arrives. An old firmware that replies that it does not know the question got the commands before it, so that counts too. Without that, the app says to the person and to the assistant that it can still be on, and shows its level as UNKNOWN. The level for the end goes out at the time that the question showed, and the app waits for the answer after that, also when the level stays the same. A test is "incomplete" when a board sends nothing for 5 seconds or at its end, when a board does not confirm a step or the end, and when the recording has one of the inputs for a shorter time than the test. To read an output back, the app turns it on as a channel. It switches nothing during a recording in which it cannot do that. A step that holds for less than a second, or for less than three samples, is refused: the board could not confirm it in time. For each step, the answer to the assistant has the time when the app sent the command and the time when the recording shows the level. Over WiFi the second one can be more than a second later.

## What an assistant may do

| Without a question | After a yes in the app | Never |
| --- | --- | --- |
| Read the boards, channels, live values, recordings, marks, alarms | Switch an output | Update firmware |
| Measure a recording, find where it passed a limit, find its frequencies, check limits | Delete a recording or an alarm | Change WiFi or network settings |
| Turn inputs on and off, set the rate, name a channel that has no name from the person | Replace a name that the person gave | Answer a question of the app |
| Start and stop the live view and its own recording, add a mark | End a recording of the person | Connect to a board by itself |
| Show a recording, a page or the demo board | | Start a log on the SD card |
| Add an alarm that shows a notice | | Add an alarm that switches an output or starts a recording |
| | | Make an input an output, because something can drive that pin |

## Each way that it can happen

Check a change against each entry.

- **The access ends:** STOP, the switch in the settings, the assistant closes, the assistant crashes, the app closes.
- **A question ends:** yes, no, no answer for two minutes, STOP, the assistant takes its request back, the board goes away.
- **Work ends:** done, STOP, the person stops the recording with the app's own button, a lost board, a full disk, the app closes.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The access is off | An assistant asks for something | Tell the assistant where the person can turn it on. The app shows nothing. |
| The app is closed | An assistant asks for something | Tell the assistant that the app must be open. Do not open it. |
| An assistant is connected | It asks for a 30 second test that switches DIO1 | Show one question with the channels, the time, each step of DIO1, its level after the test, and the limits. |
| The question shows | The person says no | Start nothing. Tell the assistant that the person declined. |
| The question shows | Nobody is there | After two minutes the question goes away. Start nothing. |
| The test runs, DIO1 is HIGH | The person presses STOP | Set DIO1 to its level for the end, save the recording, and end the connection. |
| The question shows | Another board with the same name takes the place of the board | Start nothing, also after a yes. Tell the assistant that the boards changed. |
| The test runs, each value is in its limits | The person presses STOP | The result is "incomplete" for the assistant, and in Logged Data each time that the person opens the recording. |
| A test records on board A and DIO1 of board B is HIGH | Board B is lost | End the test. The result is "incomplete", and the app says that DIO1 can still be HIGH. |
| A test records on board A, DIO1 of board B is HIGH, and no step comes for a long time | Board B is silent, and the app still calls it connected | End the test after 5 seconds without data. The result is "incomplete", and the app says that DIO1 can still be HIGH. |
| The app is busy, and a step is more than one second late | The step would come | Do not do it. End the test as "incomplete". |
| The test runs, DIO1 is HIGH | The app has an error | Set DIO1 to its level for the end, save the recording, and tell the assistant that the test ended early. |
| The test runs, DIO1 is HIGH | The cable comes out | Say in the app and to the assistant that DIO1 can still be HIGH. The result is "incomplete". |
| The test runs, DIO1 is HIGH | The USB port loses its power and the app still calls the board connected | Each later step gets no answer. End the test as "incomplete", and say in the app and to the assistant that DIO1 can still be HIGH. |
| DIO1 is HIGH, the board is silent | STOP | Send the level for the end at once. When the board does not confirm it in 8 seconds, say in the app that DIO1 can still be HIGH. |
| No test runs | The assistant switches DIO1, and the board does not confirm it | Tell the assistant that DIO1 can have either level. Do not say that it switched. |
| The test switched DIO1, and the board did not confirm it yet | Something else switches DIO1 | End the test as "incomplete": nobody knows if DIO1 had the level of the step. |
| The test runs | The program of the assistant closes | Finish the test that the person allowed, save it, and set the outputs to their level for the end. |
| The program of the assistant closed, its test runs, DIO1 is HIGH | The person presses STOP | Set DIO1 to its level for the end, save the recording, and turn the access off. |
| An assistant switched DIO1 and no test runs | The program of the assistant closes | Set DIO1 to its level for the end. |
| DIO1 is an input | The assistant wants to switch it | Refuse, and say that only the person can make it an output. |
| The person switched DIO1 after the assistant did | STOP | Leave DIO1 as the person set it. |
| The person records | The assistant asks for a recording | Refuse, and say that the person records. |
| The test ended | The assistant asks for the result | Give the values, the limits and the result of each channel. The app shows the same recording with the same result. |
| A second assistant wants to connect | One is connected | Refuse, and name the one that is connected. |

## The computer and the phone

| Difference | Intended? |
| --- | --- |
| Only the app on a computer has this | Yes: an assistant on a phone cannot start a program there. |

## Open Questions

- [ ] Must the person be able to allow one output for the whole time that the assistant is connected? Recommended: no, not at first. A test with many steps has one question already.
- [ ] Can an assistant start a log on the SD card? Recommended: not at first. A log goes on when nobody looks.
- [ ] Is the access still on at the next start of the app? Recommended: yes, unless the person pressed STOP. The bar shows when an assistant connects.
