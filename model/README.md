# Event model of the DAQiFi app

This page is the map: who acts, which workflows the app has, and which of them get written rules. Seven workflows are modelled.
Everything here is a proposal (`draft`) until the maintainer approves it.

The aim is better decisions with little text. Many defects of December 2026 were not wrong code for a known rule. Nobody had written the rule.

## The workflows

The Experimenter does all of these. "Alone" shows what the app does when nobody is there.

| Workflow | Computer | Phone | Alone | Model? |
| --- | --- | --- | --- | --- |
| Connect a board, and get it back | Several boards. WiFi, USB | One board. WiFi, and USB on Android | Connects again after a drop | **[connect-board](slices/connect-board.md)** |
| Record into the app | Yes | Yes | Starts at an alarm or stops after a set time, if the person asked for it. Stops at a lost board or a full disk, saves when it closes | **[record-session](slices/record-session.md)** |
| Switch an output at an alarm | Yes | Yes | Switches while the app streams. The board keeps the last level when the app is gone | **[switch-output](slices/switch-output.md)** |
| Import from the SD card | One log, all logs, a file from the disk | One log, all logs | – | **[import-log](slices/import-log.md)** |
| Log to the SD card | Yes, over USB | On Android, over USB | The board goes on alone | **[start-card-log](slices/start-card-log.md)**. Its rules about the board are in daqifi-core. |
| Update the firmware | Yes, over USB | No | Cannot be stopped safely half-way | **[update-firmware](slices/update-firmware.md)**. Its rules about the board are in daqifi-core. |
| Let an assistant work in the app | Yes | No | The app finishes a test that the person allowed, and asks nothing while nobody is there | **[connect-assistant](slices/connect-assistant.md)**. Not built yet. |
| Export | Yes | Yes | – | Later, only for "complete" and "saved". The file format needs tests, not a model. |
| Choose channels, rate and names | Yes | Yes | Gives them back after a reconnect | No own model. INV-CON-8 and INV-REC-3 hold the rules that matter. |
| Watch live | Yes | Yes | – | No |
| Look at a recording | Yes | Yes | – | No |
| Update the app | Yes | By the store | Can close the app | No own model. It is one of the ends of a recording and of an import. |

## Where a rule was missing

These are the groups of the confirmed app defects of the bug hunt of December 2026, with examples.

| Group | Examples | Does a model help? |
| --- | --- | --- |
| The board is shared, and one program ends the work of another | [#1604](https://github.com/daqifi/daqifi-app/pull/1604), [#1607](https://github.com/daqifi/daqifi-app/pull/1607), [#1609](https://github.com/daqifi/daqifi-app/pull/1609) | Yes, the most |
| The app claims more than it knows, or hides a failure | [#1525](https://github.com/daqifi/daqifi-app/pull/1525), [#1594](https://github.com/daqifi/daqifi-app/pull/1594), [#1605](https://github.com/daqifi/daqifi-app/pull/1605) | Yes |
| Something that must go on, or must stop, at an end | [#1504](https://github.com/daqifi/daqifi-app/pull/1504), [#1545](https://github.com/daqifi/daqifi-app/pull/1545), [#1555](https://github.com/daqifi/daqifi-app/pull/1555) | Yes, if the document lists each end |
| What a stored reading means: channel, unit, time | [#1502](https://github.com/daqifi/daqifi-app/pull/1502), [#1509](https://github.com/daqifi/daqifi-app/pull/1509), [#1516](https://github.com/daqifi/daqifi-app/pull/1516) | In part. The rule is one sentence, and the work is in the tests. |
| Arithmetic, text, layout, input | [#1517](https://github.com/daqifi/daqifi-app/pull/1517), [#1507](https://github.com/daqifi/daqifi-app/pull/1507), [#1575](https://github.com/daqifi/daqifi-app/pull/1575) | No |
| Transport details, build and release scripts | [#1521](https://github.com/daqifi/daqifi-app/pull/1521), [#1543](https://github.com/daqifi/daqifi-app/pull/1543) | No |

So these parts get **no** model: style and layout, the drawing of plots, scale expressions, file formats, transport code, scripts.

## Read a slice document

One document is one workflow, and one approval. It has the rules (`INV-…`), the ways in and out, scenarios, the differences between the computer
and the phone, and open questions with a recommendation.

[evidence.md](evidence.md) says for each rule whether `main` keeps it, and which test shows it. It also lists what the code does
differently today. [model.em](model.em) is the source of the picture. [../docs/intent.md](../docs/intent.md) has the promises and the words.

![Event model](model.svg)

## When to change the model

The event model and the slices stay in step with the code: a pull request that changes one of the modelled workflows changes the model too.
A pull request that does not is not finished, as with a missing test.

| What the pull request does | What it changes here |
| --- | --- |
| Changes a rule, an end, a start, or what the person is told | The slice document |
| Adds, removes or renames an event, a step or an actor, or a step needs a fact that no event gives it | [model.em](model.em), and the picture, which you render again |
| Makes the code keep a rule, or break it, or renames a test that is named here | The row of the rule in [evidence.md](evidence.md) |

The slices say what must be true. Where the code does not do that yet, the slice does not change to match it: evidence.md says "Partly" or "No".

A change needs a slice document only when one of these is true:

- It makes a rule, a scenario or an answered question wrong.
- It adds a way to start or to end a modelled workflow, or a new actor that can change the board or the data.
- It changes what the person can lose, or what the app says about it: "saved", "complete", "connected", "stopped".

A change does **not** need one for style, layout, plots, a typo, a refactor, a dependency, or a fix that makes the code keep a rule that is
already there. For such a fix, name the rule in the pull request and correct its row in [evidence.md](evidence.md).

Change the rule in the same pull request as the code, and read "Each way that it can happen" before you write the code. If you do not know the answer,
write an open question with a recommendation. Do not make up a rule.

New slices stay `draft`. Only the maintainer approves one. An agent never changes a status and never writes an approval. The text of a rule
can change, but its ID is never used again for another rule.

Each decision has one place:

| Decision | Place |
| --- | --- |
| What must be true for the person | A rule here |
| What must be true on the board, in the connection or in a log | A rule in [daqifi-core](https://github.com/daqifi/daqifi-core). The app names its ID and does not repeat it. |
| Where the code is, on which thread, and which traps it has | [docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md) |

A rule names behavior and no classes. ARCHITECTURE.md names classes and does not say what the person was promised.

## Check it

You need Node.js 24 and Python 3. The version of [em](https://github.com/milehimikey/em) is in `.em-version`:

```
npx --yes --ignore-scripts "@milehimikey/em@$(cat .em-version)" validate model/model.em --strict
npx --yes --ignore-scripts "@milehimikey/em@$(cat .em-version)" render model/model.em -o model/model.svg
python3 .github/scripts/check_model_evidence.py
```

The picture contains the text of the slices. If two branches change it, do not merge it by hand: take one side and render it again.
