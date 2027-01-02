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


New-Item -Force HKLM:\Software\Policies\Microsoft\Windows\Installer | Out-Null; Set-ItemProperty HKLM:\Software\Policies\Microsoft\Windows\Installer DisableMSI 0 -Type DWord   # as on Windows 10 and 11
$s = Get-AuthenticodeSignature $msi; "time stamp: $($s.TimeStamperCertificate.Subject)"
Copy-Item zz\inner.ps1 C:\Users\Public\inner.ps1
New-Item -ItemType Directory -Force C:\Users\Public\out | Out-Null; icacls C:\Users\Public\out /grant 'Users:(OI)(CI)F' | Out-Null
$p = Start-Process powershell -Credential $cred -LoadUserProfile -WorkingDirectory C:\Users\Public -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-Command','C:\Users\Public\inner.ps1 *> C:\Users\Public\out\log.txt'
if (-not $p.WaitForExit(600000)) { 'the inner part took too long' }
Get-Content C:\Users\Public\out\log.txt
Get-NetFirewallApplicationFilter | ? Program -like '*aqifi*' | Get-NetFirewallRule | Select DisplayName, Action, Direction, Profile, Enabled | Out-String
Add-Type -AssemblyName System.Drawing
Get-ChildItem C:\Users\Public\out\*.png | % { $b = [System.Drawing.Image]::FromFile($_.FullName); $t = New-Object System.Drawing.Bitmap $b, 1280, 720; $m = New-Object IO.MemoryStream; $t.Save($m, [System.Drawing.Imaging.ImageFormat]::Jpeg); "@@$($_.BaseName) $([Convert]::ToBase64String($m.ToArray()))" }
