# Cloudflare WARP, install's last resort when no winws strategy gets through: a WireGuard tunnel to Cloudflare, which
# the provider's DPI cannot read. Run as admin.
# "set" installs WireGuard for Windows if it is missing (and leaves a mark, so uninstall removes only what it added),
# registers a free WARP device the way Cloudflare's 1.1.1.1 app does, makes the tunnel service WireGuardTunnel$larp-warp
# from it, asks the site through the tunnel, stops the tunnel and prints "warp <http code>". "remove" undoes it.
param([string]$Mode, [string]$Dir, [string]$Site, [string]$Ip)
$ErrorActionPreference = 'SilentlyContinue'
$wg = Join-Path $env:ProgramFiles 'WireGuard'
$tunnel = 'larp-warp'
$service = "WireGuardTunnel`$$tunnel"
$mark = Join-Path $Dir 'installed-wireguard'
$msi = Join-Path $Dir 'wireguard-amd64-1.1.1.msi'
$keep = Join-Path $env:ProgramData 'larp'
$conf = Join-Path $keep "$tunnel.conf"
if ($Mode -eq 'set') {
  if (-not (Test-Path "$wg\wireguard.exe")) {
    Start-Process msiexec.exe -ArgumentList "/i `"$msi`" /qn /norestart DO_NOT_LAUNCH=1" -Wait
    if (-not (Test-Path "$wg\wireguard.exe")) { 'warp no-wireguard'; exit }
    New-Item -ItemType File -Force $mark | Out-Null
  }
  $private = (& "$wg\wg.exe" genkey | Out-String).Trim()
  # (from a file through cmd: from PowerShell, wg gets the key with bytes it refuses)
  $keyFile = Join-Path $Dir 'key'
  [IO.File]::WriteAllText($keyFile, "$private`n")
  $public = (cmd.exe /c "`"$wg\wg.exe`" pubkey < `"$keyFile`"" | Out-String).Trim()
  Remove-Item $keyFile
  # (the request of the 1.1.1.1 app, as wgcf sends it: https://github.com/ViRb3/wgcf)
  $body = @{ key = $public; install_id = ''; fcm_token = ''; tos = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.fffZ')
    model = 'PC'; type = 'Android'; locale = 'en_US'; key_type = 'curve25519'; tunnel_type = 'wireguard' } | ConvertTo-Json
  [Net.ServicePointManager]::SecurityProtocol = 'Tls12'
  try {
    $reg = Invoke-RestMethod -Method Post -Uri 'https://api.cloudflareclient.com/v0a5641/reg' -Body $body -TimeoutSec 20 `
      -ContentType 'application/json; charset=UTF-8' -Headers @{ 'CF-Client-Version' = 'a-6.38.9-5641' } -UserAgent '1.1.1.1/6.38.9-5641 (Android 16.0.0)'
  } catch { 'warp no-account'; exit }
  $peer = $reg.config.peers[0]; $address = $reg.config.interface.addresses
  # (the tunnel service reads this file on every start, so it stays, readable only by SYSTEM and admins)
  New-Item -ItemType Directory -Force $keep | Out-Null
  icacls.exe $keep /setowner '*S-1-5-32-544' /q | Out-Null
  icacls.exe $keep /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' /q | Out-Null
  # (AllowedIPs in two halves, not 0.0.0.0/0: with /0 WireGuard also blocks every other route, the local network too)
  Set-Content -Encoding ascii $conf @"
[Interface]
PrivateKey = $private
Address = $($address.v4)/32, $($address.v6)/128
DNS = 1.1.1.1, 1.0.0.1
MTU = 1280

[Peer]
PublicKey = $($peer.public_key)
AllowedIPs = 0.0.0.0/1, 128.0.0.0/1, ::/1, 8000::/1
Endpoint = $($peer.endpoint.v4 -replace ':0$', ':2408')
PersistentKeepalive = 25
"@
  & "$wg\wireguard.exe" /uninstalltunnelservice $tunnel 2>&1 | Out-Null
  Start-Sleep 2
  & "$wg\wireguard.exe" /installtunnelservice $conf | Out-Null
  for ($i = 0; $i -lt 20 -and (Get-Service $service).Status -ne 'Running'; $i++) { Start-Sleep -Milliseconds 500 }
  Start-Sleep 3
  $code = & curl.exe -s -o NUL -m 8 --ssl-no-revoke --resolve "${Site}:443:$Ip" -w '%{http_code}' "https://$Site/"
  "warp $code"
  Stop-Service $service -Force
  sc.exe config $service start= demand | Out-Null
} elseif ($Mode -eq 'remove') {
  if (Test-Path "$wg\wireguard.exe") { & "$wg\wireguard.exe" /uninstalltunnelservice $tunnel 2>&1 | Out-Null }
  Remove-Item -Recurse -Force $keep
  if (Test-Path $mark) {
    Start-Process msiexec.exe -ArgumentList "/x `"$msi`" /qn /norestart" -Wait
    Remove-Item $mark
  }
}
