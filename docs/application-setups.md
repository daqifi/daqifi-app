# Setups for applications

A setup has everything that the app must know for one application, such as a freezer monitor: the inputs with their
names, scales and units, the sample rate, the alarms, the math channels and the wiring. The user chooses it under
**Profiles**, **READY-MADE SETUPS**, sees what it changes, and presses **SET UP THE BOARD**.

The setups of the app are files in `Daqifi.Avalonia/Setups/Files/`. A setup that a user saves or opens is the same
kind of file, in the folder `Setups` of the app data.

## What a setup does, and what it cannot do

- It becomes a normal profile of the board, which the app activates, and normal alarms and math channels. After that
  the setup has no part in it: a later change of the file changes nothing.
- **It never switches an output on.** The file has no place for an output, and an alarm in it can only show its notice.
  A pin that is an output stays one, and the setup leaves that input out. A digital input turns on the digital
  port of the board, so a setup with one is refused while an output of that board is HIGH, has PWM or has an unknown level.
- **It turns off the alarms of the user that would see other values**: those on its inputs, and those on the math
  channels of that board. An alarm for 3 V would see 21 °C, and switch its output. They stay in the list.
- It hides the other math channels of the board, which would show wrong values: the flow of a water meter on the graph of
  a freezer. They stay in the list, and the same setup again shows its own.
- If the chosen board leaves while the page is open, the user chooses again. The page never goes on with another board.
- The page says each change before it happens. If the board changed since then, the first press shows the new list and
  changes nothing.
- It is refused during a stream on the desktop. On the phone, a stream with no recording stops and starts again.

## The file

JSON, at most 64 KB. `ApplicationSetup.Read` checks all of it, because people send each other these files. It refuses a
file with one wrong part and says which one.

```json
{
  "format": "daqifi-setup",
  "version": 1,
  "name": "Tank",
  "summary": "The level of a rain tank.",
  "isStartingPoint": true,
  "rate": 10,
  "inputs": [
    { "terminal": "AI0", "name": "Level", "sensor": "Pressure sensor at the bottom", "scale": "(x - 0.5) * 50", "unit": "cm" }
  ],
  "math": [{ "name": "Liters", "formula": "AI0 * 12" }],
  "alarms": [{ "input": "AI0", "kind": "below", "level": 20, "back": 5, "reason": "The tank is nearly empty" }],
  "wiring": [{ "from": "Output of the sensor", "to": "AI0" }],
  "notes": ["Keep the board dry."]
}
```

| Field | Meaning |
| --- | --- |
| `isStartingPoint` | Nobody has built it yet. The page says so. Take it away only after a test with the real sensors |
| `terminal` | The label on the board: `AI0` or `DIO0` |
| `scale` | The text of the **SCALING** box. Without it, the channel shows volts |
| `isExtra` | The input is off until the user chooses it |
| `back` | How far the signal must come back before the alarm is over |
| `formula` | A formula of a math channel, with the terminals or with the names of the inputs |

`format`, `version`, `name`, `rate` and one input must be there. The app ignores a field that it does not know, so a new
field that an older app can leave out needs no new version. Raise the version when an older app would do something wrong
with the file. It then asks the user to update.

A file has no serial number and no name of a board. What the user wrote in the names and the notes is in it.

## Add a setup to the app

1. Write the file in `Daqifi.Avalonia/Setups/Files/`, and add its name to `SetupLibrary.BuiltInNames`.
2. Set `isStartingPoint` until somebody has built it and checked it with a real board.
3. Put only a harmless circuit in it. Nobody can see from the app what is connected.
