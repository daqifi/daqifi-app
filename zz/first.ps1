param([string]$Out = "$PWD\out")
$ErrorActionPreference = 'Continue'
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
$A = [System.Windows.Automation.AutomationElement]; $T = [System.Windows.Automation.TreeScope]; $Any = [System.Windows.Automation.Condition]::TrueCondition
New-Item -ItemType Directory -Force $Out | Out-Null
$script:n = 0
function Say($t) { Write-Host "$(Get-Date -Format HH:mm:ss) $t" }
function Shot($name) { $script:n++
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds; $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $bmp.Save((Join-Path $Out ('{0:00}-{1}.png' -f $script:n, $name))); $g.Dispose(); $bmp.Dispose() }
$before = @($A::RootElement.FindAll($T::Children, $Any) | % { $_.Current.NativeWindowHandle })
function Elements { foreach ($w in $A::RootElement.FindAll($T::Children, $Any)) { try { if ($before -contains $w.Current.NativeWindowHandle) { continue }; $w; $w.FindAll($T::Descendants, $Any) } catch {} } }
function Show($why) { Say "== $why"; Elements | % { try { $c = $_.Current; if ($c.Name -and -not $c.IsOffscreen -and $c.ControlType.ProgrammaticName -match 'Button|Text|CheckBox|TabItem|Window|ListItem|Edit|Radio') { "   $($c.ControlType.ProgrammaticName.Replace('ControlType.','')) | $($c.Name -replace '\s+',' ')$(if(-not $c.IsEnabled){' (disabled)'})" } } catch {} } | Select -First 70 | Write-Host; Shot ($why -replace '[^A-Za-z0-9]+','-') }
function Press($what, $seconds = 20) {
  $end = (Get-Date).AddSeconds($seconds)
  do { $e = Elements | ? { try { $c = $_.Current; $c.Name -like $what -and $c.IsEnabled -and -not $c.IsOffscreen -and $c.ControlType.ProgrammaticName -match 'Button|TabItem|CheckBox|ListItem|Radio' } catch { $false } } | Select -First 1; if ($e) { break }; Start-Sleep 1 } while ((Get-Date) -lt $end)
  if (-not $e) { Say "NOT FOUND: $what"; return }
  $p = $null
  if ($e.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $p.Invoke() }
  elseif ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select() }
  elseif ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$p)) { $p.Toggle() }
  else { $r = $e.Current.BoundingRectangle; [Mouse]::Click($r.X + $r.Width/2, $r.Y + $r.Height/2) }
  Say "pressed $what"; Start-Sleep 2 }

$msi = 'C:\Users\Public\Downloads\DAQiFi-4.3.0-win-x64.msi'
New-Item -ItemType Directory -Force (Split-Path $msi) | Out-Null
Copy-Item (Get-ChildItem msi\*.msi).FullName $msi
Set-Content -Path $msi -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3`r`nHostUrl=https://github.com/"
Get-AuthenticodeSignature $msi | Format-List Status, StatusMessage, @{n='Who';e={$_.SignerCertificate.Subject}}, @{n='Until';e={$_.SignerCertificate.NotAfter}} | Out-String | Write-Host

# An ordinary user without administrator rights
Add-Type -AssemblyName System.Web
$pw = [System.Web.Security.Membership]::GeneratePassword(20, 4) + 'aA1'
$sec = ConvertTo-SecureString $pw -AsPlainText -Force
New-LocalUser kunde -Password $sec | Out-Null; Add-LocalGroupMember Users kunde
$cred = New-Object pscredential "$env:COMPUTERNAME\kunde", $sec
Set-NetFirewallProfile -All -NotifyOnListen True
Get-NetFirewallProfile | Select Name, Enabled, NotifyOnListen, DefaultInboundAction | Out-String | Write-Host

Start-Process msiexec -Credential $cred -WorkingDirectory C:\Users\Public -ArgumentList '/i', "`"$msi`"", '/l*v', 'C:\Users\Public\msi.log'
Start-Sleep 8; Show 'installer 1'
foreach ($i in 2..7) {
  $names = Elements | % { try { if ($_.Current.ControlType.ProgrammaticName -match 'Button' -and $_.Current.IsEnabled) { $_.Current.Name } } catch {} }
  $b = @('Finish','Fertig','Close','Install','Next*','OK','Yes') | ? { $x = $_; $names | ? { $_ -like $x } } | Select -First 1
  if (-not $b) { Say 'no button to go on'; Start-Sleep 10; Show "installer $i"; continue }
  $accept = Elements | ? { try { $_.Current.Name -like '*accept*' -and $_.Current.ControlType.ProgrammaticName -match 'CheckBox' } catch { $false } } | Select -First 1
  if ($accept) { Press '*accept*' }
  Press $b; Start-Sleep 6; Show "installer $i"
  if ($b -in 'Finish','Close') { break }
}
Get-ChildItem C:\Users\kunde\AppData\Local\Daqifi.App -ErrorAction Ignore | Select Name | Out-String | Write-Host
Get-ChildItem 'C:\Users\kunde\AppData\Roaming\Microsoft\Windows\Start Menu\Programs','C:\Users\kunde\Desktop','C:\ProgramData\Microsoft\Windows\Start Menu\Programs','C:\Users\Public\Desktop' -Recurse -Filter *DAQ* -ErrorAction Ignore | % FullName | Write-Host
$exe = @('C:\Users\kunde\AppData\Local\Daqifi.App\DAQiFi.exe','C:\Program Files\Daqifi.App\DAQiFi.exe') | ? { Test-Path $_ } | Select -First 1
Say "exe: $exe"
if (-not (Get-Process Daqifi.Avalonia.Desktop -ErrorAction Ignore)) { Say 'the app does not start by itself'; Start-Process $exe -Credential $cred -WorkingDirectory C:\Users\Public }
Start-Sleep 20; Show 'first start'
Press 'CONNECT A DEVICE'; Start-Sleep 12; Show 'connect no board'
Get-NetFirewallApplicationFilter | ? Program -like '*aqifi*' | Get-NetFirewallRule | Select DisplayName, Action, Direction, Profile, Enabled | Out-String | Write-Host
Press 'USB'; Start-Sleep 5; Show 'usb no board'
[System.Windows.Forms.SendKeys]::SendWait('{ESC}'); Start-Sleep 2; Show 'after escape'
Press 'TRY THE DEMO'; Start-Sleep 15; Shot 'demo'
$byId = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, 'StartLoggingToggle')
$sw = $null; foreach ($i in 1..60) { try { $sw = $A::RootElement.FindFirst($T::Descendants, $byId) } catch {}; if ($sw) { break } }
$p = $null; if ($sw -and $sw.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$p)) { $p.Toggle(); Start-Sleep 8; Shot 'recording'; $p.Toggle(); Start-Sleep 3; Shot 'recorded' } else { Say 'no REC switch' }
Press 'STOP'; Start-Sleep 2; Press 'Logged Data'; Start-Sleep 3; Show 'logged data'
Press 'Open in spreadsheet*'; Start-Sleep 8; Show 'spreadsheet'
Get-ChildItem C:\Users\kunde -Recurse -Include *.xlsx,*.csv -ErrorAction Ignore | % { "$($_.FullName) $($_.Length)" } | Write-Host
Get-ChildItem C:\Users\kunde\AppData\Local\DAQiFi -ErrorAction Ignore | Select Name, Length | Out-String | Write-Host
Copy-Item C:\Users\Public\msi.log $Out -ErrorAction Ignore
