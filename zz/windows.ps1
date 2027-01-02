param($Name, $Exe)
$h = 'o4511134234640384.ingest.us.sentry.io'
if (([System.Net.Dns]::GetHostAddresses($h) | % ToString) -join ',' -ne '127.0.0.1') { throw 'the name does not lead to this computer' }
$data = Get-ChildItem Env:LOCALAPPDATA | % Value; $data = Join-Path $data 'DAQiFi'
function Run($mode, $seconds, $send = $true) {
  $o = "$PWD\out\$Name-$mode"; New-Item -Force -ItemType Directory $o | Out-Null
  $s = if ($send) { Start-Process python -PassThru -NoNewWindow -RedirectStandardOutput "$o\log.txt" -RedirectStandardError "$o\err.txt" -ArgumentList '-I','zz\standin.py','443',$o,'zz\c.pem','zz\k.pem' }
  Start-Sleep 2
  $env:ERR_MODE = if ($mode -in 'handled','thread','ui','offline') { $mode -replace 'offline','thread' } else { '' }
  $env:DOTNET_STARTUP_HOOKS = (Resolve-Path zz\hook\out\ErrHook.dll).Path
  $p = Start-Process $Exe -PassThru -RedirectStandardError "$o\app.txt"
  $env:DOTNET_STARTUP_HOOKS = ''
  $ended = $p.WaitForExit($seconds * 1000)
  if (-not $ended) { Stop-Process -Id $p.Id -Force }
  Start-Sleep 2; if ($s) { Stop-Process -Id $s.Id -Force }
  "== $Name $mode (ended by itself: $ended)"; if ($send) { Get-Content "$o\log.txt"; Get-Content "$o\err.txt" | Select -First 5 }
  Get-Content "$o\app.txt" -ErrorAction Ignore | Select -First 3
}
Run handled 25; Run thread 25; Run ui 25
Run offline 25 $false; Run after-offline 20
"data folder: $data exists: $(Test-Path $data)"
if (Test-Path $data) { Move-Item $data "$data-$Name" }; Set-Content $data 'a file where the folder must be'
Run no-folder 25
Remove-Item $data; New-Item -ItemType Directory "$data\DAQiFiDatabase.db" | Out-Null
Run no-database 25
Remove-Item -Recurse $data
