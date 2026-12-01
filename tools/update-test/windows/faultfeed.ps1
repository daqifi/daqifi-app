# A small HTTP update feed for the Windows update tests in docs/RUNBOOK-updates.md (#352).
# Test rig only; it is not shipped.
#
# It serves the files in <Root>\feed (releases.win.json and the full .nupkg of the new version,
# copied from a release) on http://127.0.0.1:<Port>/. Point the app at it with
#   $env:DAQIFI_UPDATE_FEED = 'http://127.0.0.1:8765/'
# before you start DAQiFi.exe. The mode is read from <Root>\mode.txt on every request:
#   ok        serve the package as it is
#   truncate  send the full Content-Length, then close the connection after 20 MB
#   corrupt   send the full length, with 64 KB in the middle changed
# Every request is written to <Root>\faultfeed.log.
#
# It uses a raw TcpListener on the loopback address, so it needs no URL reservation and no
# administrator rights.
param(
  [string]$Root = (Join-Path $env:USERPROFILE 'daqifi-update-test'),
  [int]$Port = 8765
)
$feed = Join-Path $Root 'feed'
$log = Join-Path $Root 'faultfeed.log'
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
$listener.Start()
Add-Content $log "$(Get-Date -Format o) listening on 127.0.0.1:$Port"
while ($true) {
  $client = $listener.AcceptTcpClient()
  try {
    $stream = $client.GetStream()
    $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::ASCII, $false, 4096, $true)
    $requestLine = $reader.ReadLine()
    while (($line = $reader.ReadLine()) -ne $null -and $line -ne '') { }
    $mode = (Get-Content (Join-Path $Root 'mode.txt') -ErrorAction SilentlyContinue | Select-Object -First 1)
    if (-not $mode) { $mode = 'ok' }
    $path = ($requestLine -split ' ')[1]
    $name = [System.Uri]::UnescapeDataString(($path -split '\?')[0].TrimStart('/'))
    $file = Join-Path $feed (Split-Path $name -Leaf)
    Add-Content $log "$(Get-Date -Format o) $mode $requestLine"
    if (-not (Test-Path $file -PathType Leaf)) {
      $body = [System.Text.Encoding]::ASCII.GetBytes('not found')
      $head = "HTTP/1.1 404 Not Found`r`nContent-Length: $($body.Length)`r`nConnection: close`r`n`r`n"
      $hb = [System.Text.Encoding]::ASCII.GetBytes($head)
      $stream.Write($hb, 0, $hb.Length)
      $stream.Write($body, 0, $body.Length)
      continue
    }
    $bytes = [System.IO.File]::ReadAllBytes($file)
    $isPackage = $file.EndsWith('.nupkg')
    if ($isPackage -and $mode -eq 'corrupt') {
      $mid = [int]($bytes.Length / 2)
      for ($i = $mid; $i -lt $mid + 65536; $i++) { $bytes[$i] = $bytes[$i] -bxor 0x5A }
    }
    $type = if ($isPackage) { 'application/octet-stream' } else { 'application/json' }
    $head = "HTTP/1.1 200 OK`r`nContent-Type: $type`r`nContent-Length: $($bytes.Length)`r`nConnection: close`r`n`r`n"
    $hb = [System.Text.Encoding]::ASCII.GetBytes($head)
    $stream.Write($hb, 0, $hb.Length)
    $count = $bytes.Length
    if ($isPackage -and $mode -eq 'truncate') { $count = [Math]::Min(20MB, $bytes.Length) }
    $sent = 0
    while ($sent -lt $count) {
      $n = [Math]::Min(1MB, $count - $sent)
      $stream.Write($bytes, $sent, $n)
      $sent += $n
    }
    Add-Content $log "$(Get-Date -Format o) sent $sent of $($bytes.Length) bytes"
  } catch {
    Add-Content $log "$(Get-Date -Format o) error $($_.Exception.Message)"
  } finally {
    $client.Close()
  }
}
