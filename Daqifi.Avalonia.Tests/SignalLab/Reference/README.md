# Reference numbers for the signal lab

`reference.json` has test signals (as formulas, not as samples) and the numbers that the signal lab must
show for them. `tools/signal-lab/reference.py` computes them with numpy and SciPy, from textbook definitions and not
from the C# code. `ReferenceTests` makes the same signals and compares.

To make the file again, from the root of the repository (needs Python 3, numpy 2 and SciPy):

```
python3 tools/signal-lab/reference.py
```

- The result is the same at each run. The noise is SplitMix64 with a fixed seed, which both languages have.
- Each check has a `limit` and a `why`. The limit comes from the definition or from a promise in
  `docs/signal-lab.md`. Do not make it wider so that a test passes: find the error.
- The table in `docs/signal-lab-accuracy.md` comes from the output of the tests:
  `dotnet test Daqifi.Avalonia.Tests --filter "FullyQualifiedName~ReferenceTests" --logger "console;verbosity=detailed"`
