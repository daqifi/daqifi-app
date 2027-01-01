# One update of the packed Windows app on a GitHub runner: install the old version, make data, update
# through the app's own buttons, and check the result. .github/workflows/update-test-windows.yml runs it.
# An empty -From is a clean install of the new version. Test rig only.
param(
  [string]$From = '',
  [Parameter(Mandatory)][string]$To,
  [Parameter(Mandatory)][string]$Files,   # folder with the new version's files
  [string]$OldMsi = '',
  [Parameter(Mandatory)][string]$Out,     # screenshots, exports and logs
  [switch]$GitHub,                        # update from the published release, not from a local feed
  [switch]$NoOffer                        # -From with betas off must say that it is up to date
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Mouse {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] static extern void mouse_event(uint f, uint x, uint y, uint d, UIntPtr e);
  public static void Click(int x, int y) { SetCursorPos(x, y); System.Threading.Thread.Sleep(200);
    mouse_event(2, 0, 0, 0, UIntPtr.Zero); mouse_event(4, 0, 0, 0, UIntPtr.Zero); }
}
'@
[void][Mouse]::SetProcessDPIAware()
$A = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]
$Any = [System.Windows.Automation.Condition]::TrueCondition
$install = Join-Path $env:LOCALAPPDATA 'Daqifi.App'
$data = Join-Path $env:LOCALAPPDATA 'DAQiFi'
$db = Join-Path $data 'DAQiFiDatabase.db'
$docs = [Environment]::GetFolderPath('MyDocuments')
$script:shot = 0
New-Item -ItemType Directory -Force $Out | Out-Null

function Say($t) { Write-Host "$(Get-Date -Format HH:mm:ss) $t" }
function Shot($name) {
  $script:shot++
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $bmp.Save((Join-Path $Out ('{0:00}-{1}.png' -f $script:shot, $name)))
  $g.Dispose(); $bmp.Dispose()
}
function App {
  Get-Process Daqifi.Avalonia.Desktop -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -like "$install*" } | Sort-Object StartTime | Select-Object -Last 1
}
function Elements {
  $app = App
  if (-not $app) { return @() }
  $byPid = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $app.Id)
  # The window can change while it is read, above all during a stream; then UI Automation fails.
  for ($try = 1; $try -le 10; $try++) {
    try {
      $all = @(foreach ($w in $A::RootElement.FindAll($Tree::Children, $byPid)) { $w; $w.FindAll($Tree::Descendants, $Any) })
      return $all
    } catch { Start-Sleep -Milliseconds 300 }
  }
  return @()
}
# What the window says, in the log of the run.
function Show {
  Say 'on the screen:'
  Elements | ForEach-Object {
    try {
      $c = $_.Current
      if ($c.Name -and $c.ControlType.ProgrammaticName -match 'Button|Text|CheckBox|TabItem|Window') {
        "    $($c.ControlType.ProgrammaticName.Replace('ControlType.', '')) [$($c.AutomationId)] $($c.Name -replace '\s+', ' ')$(if ($c.IsOffscreen) { ' (offscreen)' })$(if (-not $c.IsEnabled) { ' (disabled)' })"
      }
    } catch {}
  } | Select-Object -First 150 | Write-Host
}
# A control by automation id or by the start of its name.
function Find($what, [switch]$Text) {
  Elements | Where-Object {
    try {
      $c = $_.Current
      ($c.AutomationId -eq $what -or $c.Name -like "$what*") -and -not $c.IsOffscreen -and
        ($Text -or ($c.IsEnabled -and $c.ControlType.ProgrammaticName -match 'Button|TabItem|CheckBox'))
    } catch { $false }
  } | Select-Object -First 1
}
function WaitFor($what, $seconds = 60, [switch]$Text) {
  $end = (Get-Date).AddSeconds($seconds)
  do { $e = Find $what -Text:$Text; if ($e) { return $e }; Start-Sleep 1 } while ((Get-Date) -lt $end)
  Shot 'not-found'
  Show
  throw "not on the screen after $seconds s: $what"
}
function Press($what, $seconds = 60) {
  $e = WaitFor $what $seconds
  $name = $e.Current.Name
  $p = $null
  if ($e.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $p.Invoke() }
  elseif ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select() }
  elseif ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$p)) { $p.Toggle() }
  else { $r = $e.Current.BoundingRectangle; [Mouse]::Click($r.X + $r.Width / 2, $r.Y + $r.Height / 2) }
  Say "pressed $what ($name)"
  Start-Sleep 2
}
function Title { $a = App; if ($a) { $a.Refresh(); $a.MainWindowTitle } }
function WaitTitle($v, $seconds) {
  $end = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $end) { if ((Title) -like "*v$v*") { Say "title: $(Title)"; return }; Start-Sleep 2 }
  Shot 'title'; throw "the window does not say v$v but '$(Title)'"
}
function Close-App {
  $a = App
  if (-not $a) { return }
  [void]$a.CloseMainWindow()
  if (-not $a.WaitForExit(30000)) { Shot 'close'; throw 'the app did not close' }
  Say 'app closed'
}
# Runs SQL on the closed app's database, prints one line per row.
function Sql($file) { python (Join-Path $PSScriptRoot 'ci_db.py') $file $db; if ($LASTEXITCODE) { throw "ci_db.py $file failed" } }
# Records the demo board for 30 s and closes the app. The window can't be searched during a stream,
# because it changes all the time, so the switch is kept from the start for the stop.
function Record-Demo($name) {
  if (-not (Find 'StartLoggingToggle')) { Press 'Live Graph' }
  if (Find 'TRY THE DEMO') { Press 'TRY THE DEMO' }
  # The demo streams by now, so look for this one control and not through the whole window.
  $byId = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, 'StartLoggingToggle')
  $byPid = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, (App).Id)
  $switch = $null
  $end = (Get-Date).AddSeconds(90)
  while (-not $switch -and (Get-Date) -lt $end) {
    try {
      $found = $A::RootElement.FindFirst($Tree::Children, $byPid).FindFirst($Tree::Descendants, $byId)
      if ($found -and $found.Current.IsEnabled) { $switch = $found }
    } catch { }
    if (-not $switch) { Start-Sleep -Milliseconds 300 }
  }
  if (-not $switch) { Shot 'no-switch'; throw 'the record switch was not found or stayed off' }
  $p = $null
  if (-not $switch.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$p)) { throw 'the record switch cannot be pressed' }
  $p.Toggle()
  Start-Sleep 5
  if ("$($p.Current.ToggleState)" -ne 'On') { throw 'the recording did not start' }
  Say 'recording'
  Start-Sleep 30
  Shot "$name-recording"
  $p.Toggle()
  Start-Sleep 5
  if ("$($p.Current.ToggleState)" -ne 'Off') { throw 'the recording did not stop' }
  Say 'recording stopped'
  Shot "$name-recorded"
  Close-App
}
function Reopen($v) { Start-Copy; WaitTitle $v 90; Start-Sleep 5 }
function Export-First($name) {
  Press 'Logged Data'
  $before = @(Get-ChildItem $docs -Recurse -Filter *.csv | ForEach-Object FullName)
  $e = WaitFor 'Export session' 30
  Press 'Export session'
  $dialog = WaitFor 'Export location' 20 -Text
  Shot "$name-export"
  # The dialog's own button is named exactly Export.
  $b = Elements | Where-Object { $_.Current.Name -ceq 'Export' -and $_.Current.ControlType.ProgrammaticName -eq 'ControlType.Button' -and -not $_.Current.IsOffscreen } | Select-Object -First 1
  if (-not $b) { throw 'no Export button in the dialog' }
  $p = $null; [void]$b.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$p); $p.Invoke()
  Press 'Done' 60
  $new = @(Get-ChildItem $docs -Recurse -Filter *.csv | Where-Object { $before -notcontains $_.FullName })
  if ($new.Count -ne 1) { throw "expected one new CSV file, found $($new.Count)" }
  $lines = [System.IO.File]::ReadAllLines($new[0].FullName)
  Copy-Item $new[0].FullName (Join-Path $Out "$name.csv")
  Say "exported $($new[0].Name): $($lines.Count) lines; first: $($lines[0]) | $($lines[1])"
  if ($lines.Count -lt 100) { throw 'the export is too short' }
  if ($lines[1] -notmatch ';') { throw 'the export does not use the semicolon that was set' }
}
function Start-Copy { Start-Process (Join-Path $install 'DAQiFi.exe') }

$first = if ($From) { $From } else { $To }
$msi = if ($From) { $OldMsi } else { Join-Path $Files "DAQiFi-$To-win-x64.msi" }
Say "install $first"
$p = Start-Process msiexec -ArgumentList '/i', "`"$msi`"", '/qn', '/l*v', "`"$Out\msi.log`"" -Wait -PassThru
if ($p.ExitCode -ne 0) { throw "msiexec: $($p.ExitCode)" }

$feedLog = $null
if ($From -and -not $GitHub) {
  $root = Join-Path $env:RUNNER_TEMP 'update-feed'
  New-Item -ItemType Directory -Force (Join-Path $root 'feed') | Out-Null
  Copy-Item (Join-Path $Files 'releases.win.json'), (Join-Path $Files 'RELEASES'), (Join-Path $Files "Daqifi.App-$To-full.nupkg") (Join-Path $root 'feed')
  Set-Content (Join-Path $root 'mode.txt') ok
  $feedLog = Join-Path $root 'faultfeed.log'
  $feed = Start-Process powershell -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSScriptRoot\faultfeed.ps1`"", '-Root', "`"$root`""
  $env:DAQIFI_UPDATE_FEED = 'http://127.0.0.1:8765/'
}
try {
  Start-Copy
  WaitTitle $first 90
  Start-Sleep 5
  Shot 'first-start'
  Press 'Settings'
  Press 'SEMICOLON'
  Shot 'settings'
  if ($NoOffer) {
    [void](WaitFor 'Up to date' 90 -Text)
    Start-Sleep 5
    if (Find 'Download update') { throw 'an update is offered with betas off' }
    Show
    Say 'PASS'
    return
  }
  [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
  Start-Sleep 1
  Press 'Live Graph'
  if (Find 'TRY THE DEMO') {
    Record-Demo 'first'
  } else {
    # Before 4.2 there is no demo board, so the recording is written into the database that the
    # old version made itself.
    Close-App
    Sql 'seed'
    Reopen $first
    Close-App
  }
  if (-not $From) {
    Reopen $To
    Export-First 'new'
    Close-App
    Sql 'show'
  } else {
    Sql 'save'
    Set-Content (Join-Path $data 'marker.txt') 'keep me'
    Start-Copy
    WaitTitle $From 90
    Start-Sleep 5
    Press 'Settings'
    # A stable version must reach the users who do not get betas.
    $want = if ($To -like '*-*') { 'On' } else { 'Off' }
    $beta = WaitFor 'Receive beta updates' 30
    $p = $null
    if (-not $beta.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$p)) { throw 'the switch Receive beta updates cannot be read' }
    if ("$($p.Current.ToggleState)" -ne $want) { $p.Toggle() }
    for ($i = 0; "$($p.Current.ToggleState)" -ne $want; $i++) {
      if ($i -ge 20) { throw "Receive beta updates did not turn $want" }
      Start-Sleep -Milliseconds 500
    }
    Say "Receive beta updates is $want"
    if (-not (Find 'Download update')) { Start-Sleep 30; if (Find 'Check now') { Press 'Check now' } }
    [void](WaitFor 'Download update' 90)
    if ($GitHub) { Start-Sleep 5; Show }   # the release notes under the button
    Press 'Download update'
    Shot 'download'
    [void](WaitFor 'Restart to update' 180)
    $old = (App).Id
    Press 'Restart to update'
    WaitTitle $To 180
    if ((App).Id -eq $old) { throw 'the app did not restart' }
    Start-Sleep 40
    Press 'Settings'
    [void](WaitFor 'Up to date' 60 -Text)
    Shot 'updated'
    Say "Up to date"
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep 1
    Export-First 'old'
    Record-Demo 'second'
    Reopen $To
    Export-First 'new'
    Shot 'logged-data'
    Close-App
    Sql 'compare'
    if ((Get-Content (Join-Path $data 'marker.txt')) -ne 'keep me') { throw 'the marker file changed' }
    if ($feedLog) { Copy-Item $feedLog $Out }
  }
  if (-not (Select-String -Path (Join-Path $data 'DAQifiConfiguration.xml') -Pattern ';' -SimpleMatch -Quiet)) { throw 'the semicolon setting is lost' }

  $version = Select-String -Path (Join-Path $install 'current\sq.version') -Pattern "<version>$([regex]::Escape($To))</version>" -Quiet
  if (-not $version) { throw 'sq.version is not the new version' }
  $entry = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' | Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -like 'DAQiFi*' }
  $entry | ForEach-Object { Say "Apps entry: $($_.DisplayName) $($_.DisplayVersion)" }
  $signed = @("$install\DAQiFi.exe", "$install\Update.exe", "$install\current\Daqifi.Avalonia.Desktop.exe", "$install\current\Daqifi.Avalonia.dll", (Join-Path $Files "DAQiFi-$To-win-x64.msi"))
  foreach ($f in $signed) {
    $s = Get-AuthenticodeSignature -LiteralPath $f
    $who = if ($s.SignerCertificate) { $s.SignerCertificate.GetNameInfo('SimpleName', $false) } else { '' }
    Say "signature $(Split-Path $f -Leaf): $($s.Status), $who"
    if ($s.Status -ne 'Valid' -or $who -ne 'DAQiFi, LLC') { throw "bad signature: $f" }
  }
  Say 'PASS'
} catch {
  try { Shot 'failed'; if ($feedLog) { Get-Content $feedLog -ErrorAction SilentlyContinue | Write-Host } } catch {}
  throw
} finally {
  if ($feedLog) { Stop-Process -Id $feed.Id -Force -ErrorAction SilentlyContinue }
  Get-ChildItem $data -Filter *.log -Recurse -ErrorAction SilentlyContinue | Copy-Item -Destination $Out -ErrorAction SilentlyContinue
}
