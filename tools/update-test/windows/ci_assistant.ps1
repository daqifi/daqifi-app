# Steps A7 and A8 of the AI assistant on a GitHub runner: install one version, read a value as an assistant
# does, and update the app while the assistant is connected. Test rig only.
param(
  [Parameter(Mandatory)][string]$From,
  [Parameter(Mandatory)][string]$To,
  [Parameter(Mandatory)][string]$OldMsi,
  [Parameter(Mandatory)][string]$Files,   # the vpk output of the new version
  [Parameter(Mandatory)][string]$Out
)
$here = $PSScriptRoot
# The helpers of the update test: all of ci_update.ps1 between its parameters and its first step.
$text = Get-Content (Join-Path $here 'ci_update.ps1') -Raw
$start = $text.IndexOf('$ErrorActionPreference'); $end = $text.IndexOf('$first = if')
if ($start -lt 0 -or $end -lt $start) { throw 'ci_update.ps1 has changed' }
. ([scriptblock]::Create($text.Substring($start, $end - $start)))
# The assistant is a second process of the same program, and it has no window.
$script:pin = 0   # the window to work with, while a second one is open
function App {
  $one = if ($script:pin) { Get-Process -Id $script:pin -ErrorAction SilentlyContinue }
  if ($one) { return $one }
  Get-CimInstance Win32_Process -Filter "Name='Daqifi.Avalonia.Desktop.exe'" |
    Where-Object { $_.ExecutablePath -like "$install*" -and $_.CommandLine -notlike '*--assistant*' } |
    Sort-Object CreationDate | Select-Object -Last 1 |
    ForEach-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue }
}
function Programs {
  Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like "$install*" } |
    ForEach-Object { "    $($_.ProcessId) $($_.CommandLine)" } | Write-Host
}
function Hold-BySecondWindow {
  param($case)
  Say "a second window must hold the update, $case"
  $script:pin = (App).Id
  $second = Start-Process (Join-Path $install 'current\Daqifi.Avalonia.Desktop.exe') -PassThru
  Start-Sleep 15
  if ($second.HasExited) { throw 'the second window did not stay open' }
  Programs
  Press 'Restart to update'
  [void](WaitFor "DAQiFi $To is ready. Restart when other copies" 30 -Text)
  Shot 'second-window'
  Start-Sleep 12   # the text can be from the case before; an update would have started by now
  Say 'the update waits'
  if ((Title) -notlike "*v$From*") { throw 'the update did not wait for the second window' }
  [void]$second.CloseMainWindow()
  if (-not $second.WaitForExit(30000)) { throw 'the second window did not close' }
  Say 'the second window held the update, and is closed'
  Start-Sleep 3
}
$check = Join-Path $here '..\assistant_check.py'

Say "install $From"
$p = Start-Process msiexec -ArgumentList '/i', "`"$OldMsi`"", '/qn', '/l*v', "`"$Out\msi.log`"" -Wait -PassThru
if ($p.ExitCode -ne 0) { throw "msiexec: $($p.ExitCode)" }
$env:DAQIFI_UPDATE_FEED = $Files
$helper = $null
try {
  New-Item -ItemType Directory -Force $data | Out-Null
  Set-Content (Join-Path $data 'Assistant.json') '{"isAllowed":true}' -Encoding ascii
  Start-Copy
  WaitTitle $From 90
  Start-Sleep 5
  Press 'Live Graph'
  Press 'TRY THE DEMO'
  Start-Sleep 10
  Shot 'demo'
  Say 'A7: a value through the installed program'
  python $check check
  $a7 = $LASTEXITCODE
  Say "A7 ended with $a7"
  Close-App

  Start-Copy
  WaitTitle $From 90
  Start-Sleep 5
  Press 'Settings'
  if (-not (Find 'Download update')) { Start-Sleep 20; if (Find 'Check now') { Press 'Check now' } }
  Press 'Download update' 90
  [void](WaitFor 'Restart to update' 180)
  Hold-BySecondWindow 'alone'
  Say 'A8: the assistant connects'
  $helper = Start-Process python -ArgumentList '-u', "`"$check`"", 'update', '--no-value', '--minutes', '8' -PassThru -NoNewWindow `
    -RedirectStandardOutput (Join-Path $Out 'assistant.txt') -RedirectStandardError (Join-Path $Out 'assistant-errors.txt')
  [void]$helper.Handle   # without this, ExitCode is empty later
  $end = (Get-Date).AddSeconds(60)
  while (-not (Select-String -Path (Join-Path $Out 'assistant.txt') -Pattern 'NOW install' -Quiet)) {
    if ($helper.HasExited -or (Get-Date) -gt $end) { Get-Content (Join-Path $Out 'assistant.txt'); throw 'the assistant did not connect' }
    Start-Sleep 1
  }
  Programs
  Shot 'connected'
  Hold-BySecondWindow 'with the assistant'
  Press 'Restart to update'
  Start-Sleep 3
  Shot 'restarting'
  WaitTitle $To 240
  Say 'the app was updated'
  Programs
  if (-not $helper.WaitForExit(180000)) { throw 'the assistant did not end' }
  Shot 'updated'
  if ($helper.ExitCode -ne 0) { throw "A8: the assistant ended with $($helper.ExitCode)" }
  $left = @(Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like "$install*" -and $_.CommandLine -like '*--assistant*' })
  if ($left.Count) { Programs; throw 'a program of the assistant was left behind' }
  if ($a7 -ne 0) { throw "A7 ended with $a7" }
  Say 'PASS'
} catch {
  try { Shot 'failed'; Programs; Show } catch {}
  throw
} finally {
  Get-Content (Join-Path $Out 'assistant.txt'), (Join-Path $Out 'assistant-errors.txt') -ErrorAction SilentlyContinue | Write-Host
  if ($helper -and -not $helper.HasExited) { Stop-Process -Id $helper.Id -Force -ErrorAction SilentlyContinue }
  Get-ChildItem $data, $install -Filter *.log -Recurse -ErrorAction SilentlyContinue | Copy-Item -Destination $Out -ErrorAction SilentlyContinue
}
