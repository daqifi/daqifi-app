# Vendored: OxyPlot.Avalonia

- Upstream: https://github.com/oxyplot/oxyplot-avalonia (`Source/OxyPlot.Avalonia/`)
- Commit: `9913a97d79a75585abd0ee5b417739ac52bca4c6` (master, 2024-08-03)
- License: MIT (see LICENSE, copied from the upstream repo root)

## Why vendored

The latest NuGet release (`OxyPlot.Avalonia 2.1.0`) targets **Avalonia 0.10.11**
and fails at runtime under Avalonia 11 with
`FileNotFoundException: Avalonia.Visuals, Version=0.10.11.0` the moment a
`PlotView` is constructed (caught by the first `dotnet run` smoke test through
the ported App host). Upstream master has had Avalonia 11 support since 2023
but has never been published to NuGet, and the Avalonia-11 packages that do
exist on NuGet are low-download third-party forks. Building the official
source pinned at a commit is the safer supply chain.

## Local modifications

- `OxyPlot.Avalonia.csproj`: `GeneratePackageOnBuild` True → False (we consume
  it as a ProjectReference, not a package).
- `OxyPlot.Avalonia.csproj`: `<PackageId>Oxyplot.Avalonia</PackageId>` dropped
  (#106). Upstream's value differs from the project's own name only in the case
  of one letter — `Oxyplot` vs `OxyPlot` — and NuGet resolved that mismatch
  differently on a case-insensitive filesystem than on a case-sensitive one, so
  the project's key in every `packages.lock.json` came out `oxyplot.avalonia`
  when derived on macOS and `Oxyplot.Avalonia` when derived on Linux. The
  committed files could satisfy one host or the other, never both. With the
  property gone the id falls back to `AssemblyName`, which is already
  `OxyPlot.Avalonia`, and both hosts derive the same key. Nothing is lost: this
  is never packed (see above) and is referenced by path, so the property had no
  reader. Restore it only alongside `GeneratePackageOnBuild`, and expect the
  lock-file split to come back with it.
- `Directory.Build.props` (this directory, not upstream): pins
  `AvaloniaVersion` to the app's exact version (currently **12.2.0**) and
  `OxyPlotCoreVersion` to 2.2.0 — upstream reads both from
  `Source/Directory.Build.props` (11.0.0 / 2.1.2), which is not part of the
  vendored subtree. Also sets `RestorePackagesWithLockFile` (this subtree has
  its own `Directory.Build.props`, so it does not inherit the repo-root one)
  and pins `AvaloniaUseCompiledBindingsByDefault=false` — see below.
- `OxyPlot.Avalonia.csproj.DotSettings` dropped.
- `CanvasRenderContext.cs`: the constructor sets
  `BalancedLineDrawingThicknessLimit` to `0` (upstream: `3.5`). With `3.5`,
  every line thinner than 3.5 px (a `LineSeries` is 2 px by default) went to
  `DrawLineBalanced`, which split it into up to `MaxPolylinesPerLine` (64)
  separate `Polyline` controls. At 16 channels that was about 1000 new controls
  per redraw, each one styled, measured, clipped and attached. The split is a
  WPF workaround: its comment says it is there "to improve WPF performance",
  and upstream OxyPlot's own WPF screen renderer dropped it in 2.1 (#1673) and
  draws each line as one `Path`; only its XAML-export context kept it. On
  Avalonia's Skia renderer one long path is cheap, so each line is now one
  `Polyline` again. The anti-aliasing decision is the same call in both paths.
  `DrawLineBalanced` is left in place (unused) to keep the diff from upstream
  small; set the property above 0 to bring it back.

### Only the files that the app uses

The app makes its plots in code (`PlotModel` and the series and axes of the `OxyPlot.Core` package) and shows them with
`PlotView`. Upstream also has controls to write a plot in XAML. Nothing here used them, so their files are deleted:
`Annotations/`, `Axes/`, `Legends/`, `Series/`, `Plot.cs`, `Plot.Properties.cs`, `IPlot.cs`, `MoreColors.cs`,
`Converters/OxyColorConverter.cs`, `Extensions/`, the exporters (`PngExporter.cs`, `SvgExporter.cs`, `PlotBase.Export.cs`), and the style
of `Plot` in `Themes/Default.axaml`. Take a file back from the commit above if the app needs it.

### Avalonia 12 support (applied 2026-07-28, port issue #71)

Upstream has no Avalonia 12 release, but
[upstream PR #74](https://github.com/oxyplot/oxyplot-avalonia/pull/74)
("added support for avalonia 12") does. Its library changes apply cleanly here
because **the vendored pin `9913a97` is that PR's merge base** — upstream master
has not moved since 2024-08. Applied:

- `OxyPlot.Avalonia.csproj`: `netstandard2.0` → `net10.0`. Avalonia 12 dropped
  .NET Standard entirely.
- `PlotBase.cs`: added `using global::Avalonia.Input.Platform;` —
  `IClipboard.SetTextAsync` moved off the interface to an extension method.

Deliberately **not** taken from PR #74: its `Themes/Default.axaml` hunk adding
`x:DataType="oxy:TrackerHitResult"` to the tracker `ControlTemplate`s. Avalonia
12 flips `AvaloniaUseCompiledBindingsByDefault` to true, which is what makes
those `{Binding Position}` bindings need a data type; pinning the property false
in this directory's `Directory.Build.props` has the same effect in one line and
keeps the vendored source a smaller diff from upstream master, which matters for
the next re-sync. If PR #74 ever merges upstream, prefer adopting its version
wholesale at that point.

Verified after the upgrade: `PngExporter` (the app's session-PNG export, which
PR #74 does **not** cover — it renders off the visual tree via
`RenderTargetBitmap.Render` + `Save`) produces a valid 25 KB PNG under 12.0.5,
and `PlotView` draws live series on a real device at 16 ch @ 100 Hz (port #72).

### Render performance (applied 2026-11-29)

Two changes in `CanvasRenderContext.cs`. Neither changes what is drawn.

- `DrawLineBalanced` called `ShouldUseAntiAliasingForLine(edgeRenderingMode, points)`
  once per point. That call scans the whole point list (`IsStraightLine`) and only
  stops early at the first diagonal segment, so a line made only of horizontal and
  vertical segments (a decimated digital channel) cost O(n²). It is now computed
  once before the loop, as `DrawLine` already does. The result cannot change
  inside the loop: it depends only on the mode and the points, and the loop does
  not modify either.
- `MeasureText` caches its result per instance, keyed by
  (text, font family, font size, font weight), and clears the cache when it
  reaches 1024 entries. This is safe because the `TextBlock` it measures is never
  attached to the visual tree: no inherited font, style or render scaling can
  change the result. `DrawText` is deliberately not cached. Its `TextBlock` is
  attached to the canvas, so its measured size does depend on inherited
  properties and on the render scaling (layout rounding).

If upstream is re-synced, re-apply both, or check that upstream fixed them.

### Cancelled touch (applied 2026-12-17, issue #1174)

`PlotBase.Events.cs` adds an `OnPointerCaptureLost` override. Upstream removes a
finger from `TouchPositions` only in `OnPointerReleased`. When the system
cancels a touch, or another element takes the capture, Avalonia raises only
`PointerCaptureLost`, so the finger stayed in the list and the next one-finger
drag counted as a pinch. The override removes the touch pointer and, when no
finger is left, calls `HandleTouchCompleted`. `OnPointerReleased` now releases a
touch pointer's capture after it removes the finger (upstream released it first),
so that the override does not end the same touch a second time. The mouse path
is unchanged.

If upstream is re-synced, re-apply this, or check that upstream fixed it.

## Retire when

An official `OxyPlot.Avalonia` NuGet release targets the Avalonia version this
app is on — swap the ProjectReference back to a PackageReference and delete this
directory. As of 2026-07-28 the latest release (2.1.0) still targets Avalonia
0.10, and upstream has published nothing for 11 either, so this is not close.
