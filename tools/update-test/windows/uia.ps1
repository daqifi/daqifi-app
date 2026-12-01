# Reads and presses controls in the running DAQiFi window through UI Automation, for the update
# tests in docs/RUNBOOK-updates.md (#352). Test rig only.
#
#   uia.ps1                     list the named buttons and text in the newest DAQiFi window
#   uia.ps1 -Press 'Settings'   press the first visible, enabled button whose name starts with
#                               that text, wait, then list again
#
# With -Press, the exit code is 1 if no such button exists, if it supports neither Invoke nor
# Toggle, or if the action fails. "pressed" is printed only after the action returns.
#
# Run it as the logged-in user (from the VM host: prlctl exec "<vm>" --current-user powershell
# -NoProfile -ExecutionPolicy Bypass -File <path>\uia.ps1 ...). Inline -Command strings break on
# the quoting; use the file.
param([string]$Press)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]
$app = Get-Process Daqifi.Avalonia.Desktop -ErrorAction SilentlyContinue |
  Where-Object { $_.Path -like '*Daqifi.App*' } | Sort-Object StartTime | Select-Object -Last 1
if (-not $app) { 'no DAQiFi process from a Daqifi.App install is running'; exit 1 }
$byPid = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $app.Id)

function Show-Window {
  foreach ($w in $A::RootElement.FindAll($Tree::Children, $byPid)) {
    "--- window: $($w.Current.Name) (pid $($app.Id))"
    foreach ($e in $w.FindAll($Tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      $c = $e.Current
      if ($c.Name -and -not $c.IsOffscreen -and $c.ControlType.ProgrammaticName -match 'Button|Text') {
        '{0,-7} {1}' -f $c.ControlType.ProgrammaticName.Replace('ControlType.', ''), ($c.Name -replace '\s+', ' ')
      }
    }
  }
}

if ($Press) {
  $win = $A::RootElement.FindFirst($Tree::Children, $byPid)
  if (-not $win) { 'the DAQiFi process has no window'; exit 1 }
  $target = $win.FindAll($Tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition) |
    Where-Object {
      $c = $_.Current
      $c.Name -like "$Press*" -and $c.ControlType.ProgrammaticName -eq 'ControlType.Button' -and
        $c.IsEnabled -and -not $c.IsOffscreen
    } |
    Select-Object -First 1
  if (-not $target) { "no visible, enabled button named $Press*"; exit 1 }
  # The name can change when the button is pressed (Download update becomes Cancel), so keep it.
  $name = $target.Current.Name
  $pattern = $null
  try {
    if ($target.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) { $pattern.Invoke() }
    elseif ($target.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) { $pattern.Toggle() }
    else { "the button $name supports neither Invoke nor Toggle"; exit 1 }
  } catch {
    "pressing $name failed: $($_.Exception.Message)"; exit 1
  }
  "pressed: $name"
  Start-Sleep -Seconds 3
}
Show-Window
