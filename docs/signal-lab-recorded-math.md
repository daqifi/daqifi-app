# Math channels in a recording: design

Status: a proposal. Nothing of this is built. It needs a decision, because it changes what a recording stores.

## What is missing

A math channel is computed live and is not in the recording. So Logged Data and the CSV export do not have it. The
user must write the formula again in another program.

## What must be true

1. A recording never loses a real channel because of a math channel.
2. The user can correct a wrong formula after the test.
3. The export has the math channel, with the same values that the live graph had.
4. An older build of the app opens the recording and shows the real channels.

## The choices

| | A. Keep the formula | B. Keep the values | C. Keep both |
| --- | --- | --- | --- |
| What is stored | name, formula, colour | one more row or chunk for each frame | A and B |
| Size of a recording with 4 channels and 1 math channel | no change | about 25 % more | about 25 % more |
| A wrong formula can be corrected | yes | no | yes, and then the values are old |
| The recording can fall behind at a high rate | no | yes, more to write | yes |
| Work to open a recording | the app computes it again | none | none |

## Proposal: A

```mermaid
flowchart LR
  START["Recording starts"] --> META["Formulas go into the channel list of the device"]
  META --> OPEN["Logged Data opens the recording"]
  OPEN --> READ["Read the input channels"]
  READ --> CALC["MathExpression: join by time, compute"]
  CALC --> PLOT["Plot, statistics, lab"]
  CALC --> CSV["CSV export"]
```

- `SessionDeviceMetadata.Channels` is JSON with a version. A second list, `Math`, can have the name, the formula and the
  colour. The table does not change, so there is no migration. A build that does not know `Math` must ignore it. That is
  the first thing to test.
- The formula uses the recorded names. A rename during a recording is a case to test: the list must have the names
  that the samples have.
- The code that computes is there: `MathExpression`, and the join by time in `MathTask`. The join must move to a class
  that a recording can use too.
- The plot reads a math channel in the same windows as its inputs. A minimum and a maximum of the inputs do **not** give
  those of the result, so a long recording must compute from the samples, or say `≈` as it does now for a mean.
- The editor of the live graph can edit the formula of a recording. The original stays, with a way back to it.

## Pass criteria

| No. | What | Pass if |
| --- | --- | --- |
| M1 | Live values against the values from the recording | equal for each frame |
| M2 | A recording with `Math`, in the build before this change | opens, with all the real channels |
| M3 | 16 channels at the maximum rate, 4 math channels | no sample is lost, and the file is not larger than 1 KB more |
| M4 | A 1 hour recording at 1 kHz | the first picture comes at most 0.5 s later than without math |
| M5 | A rename, a channel that is off, a formula with an error | the recording opens, and the math channel says what is wrong |

## The decision

**Does a recording keep the formula (A), the values (B), or both (C)?** The proposal is A. It adds nothing to the load of
a recording, and a mistake in a formula does not cost a test.
