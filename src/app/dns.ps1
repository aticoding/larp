param([string]$Mode, [string]$Backup, [string]$Name, [string]$Expect, [string]$Proxy)
$ErrorActionPreference = 'SilentlyContinue'
# (ConvertFrom-Json gives a JSON array as one object in PowerShell 5.1: ForEach-Object takes it apart)
function Read-Backup { if (Test-Path $Backup) { Get-Content $Backup -Raw | ConvertFrom-Json | ForEach-Object { $_ } } }
# true when this PC's DNS gives one of the site's real addresses
function Test-Dns {
  Clear-DnsClientCache
  $got = @(Resolve-DnsName -Name $Name -Type A -DnsOnly | Where-Object { $_.Type -eq 'A' } | ForEach-Object { $_.IPAddress })
  [bool]($got | Where-Object { ($Expect -split ',') -contains $_ })
}
function Remove-Proxy { Stop-Service larp-dns -Force; sc.exe delete larp-dns | Out-Null }
$v4 = @('1.1.1.1', '1.0.0.1'); $v6 = @('2606:4700:4700::1111', '2606:4700:4700::1001')
# how Windows had DNS over HTTPS for Cloudflare's addresses before the first install (Windows 11 knows them already)
$doh = Join-Path (Split-Path $Backup) 'dns-doh.json'
$hasDoh = [bool](Get-Command Get-DnsClientDohServerAddress)
if ($Mode -eq 'set') {
  if ($hasDoh -and -not (Test-Path $doh)) {
    $was = foreach ($ip in $v4 + $v6) {
      $d = Get-DnsClientDohServerAddress -ServerAddress $ip
      [pscustomobject]@{ ip = $ip; known = [bool]$d; template = "$($d.DohTemplate)"
        fallback = [bool]$d.AllowFallbackToUdp; upgrade = [bool]$d.AutoUpgrade }
    }
    ConvertTo-Json @($was) | Set-Content -Encoding UTF8 $doh
  }
  # (Windows 10 has no DoH cmdlets: there the DNS is plain Cloudflare)
  foreach ($ip in $v4 + $v6) {
    if (Get-DnsClientDohServerAddress -ServerAddress $ip) {
      Set-DnsClientDohServerAddress -ServerAddress $ip -DohTemplate 'https://cloudflare-dns.com/dns-query' -AllowFallbackToUdp $true -AutoUpgrade $true
    } else {
      Add-DnsClientDohServerAddress -ServerAddress $ip -DohTemplate 'https://cloudflare-dns.com/dns-query' -AllowFallbackToUdp $true -AutoUpgrade $true
    }
  }
  # the connected adapters and the physical ones (Wi-Fi while on cable now, and the other way round)
  $connected = @(Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway -and $_.NetAdapter.Status -eq 'Up' } | ForEach-Object { $_.NetAdapter })
  $adapters = @(@($connected + @(Get-NetAdapter -Physical)) | Sort-Object InterfaceGuid -Unique)
  # (an adapter already in the backup, from an earlier install, keeps its first, real DNS there)
  $saved = @(Read-Backup)
  foreach ($a in $adapters) {
    $guid = $a.InterfaceGuid
    if (@($saved | Where-Object guid -eq $guid).Count -eq 0) {
      $static = (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\$guid").NameServer
      $saved += [pscustomobject]@{ guid = $guid; static = "$static"
        servers = @((Get-DnsClientServerAddress -InterfaceIndex $a.ifIndex).ServerAddresses) }
    }
    Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ServerAddresses ($v4 + $v6)
  }
  ConvertTo-Json @($saved) -Depth 3 | Set-Content -Encoding UTF8 $Backup
  if (Test-Dns) { 'dns ok'; exit }
  # the provider answers even for Cloudflare's address (plain DNS on Windows 10, or DoH blocked): dnscrypt-proxy, the
  # service larp-dns, answers on this PC and asks over HTTPS; Cloudflare stays second, for when it does not run
  if (-not (Test-Path "$Proxy\dnscrypt-proxy.exe")) { 'dns lies'; exit }
  Remove-Proxy
  New-Service -Name larp-dns -DisplayName 'larp DNS' -StartupType Automatic -Description 'dnscrypt-proxy for larp: DNS over HTTPS' `
    -BinaryPathName "`"$Proxy\dnscrypt-proxy.exe`" -config `"$Proxy\dnscrypt-proxy.toml`"" | Out-Null
  Start-Service larp-dns
  Start-Sleep 3
  foreach ($a in $adapters) { Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ServerAddresses @('127.0.0.1', '::1', $v4[0]) }
  if (Test-Dns) { 'dns ok proxy'; exit }
  foreach ($a in $adapters) { Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ServerAddresses ($v4 + $v6) }
  Remove-Proxy
  'dns lies'
} elseif ($Mode -eq 'reset' -or $Mode -eq 'purge') {
  foreach ($s in Read-Backup) {
    $a = Get-NetAdapter | Where-Object InterfaceGuid -eq $s.guid
    if (-not $a) { continue }
    if ([string]::IsNullOrWhiteSpace($s.static)) { Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ResetServerAddresses }
    else { Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ServerAddresses @($s.servers) }
  }
  Remove-Item $Backup
  # ("delete everything" only)
  if ($Mode -eq 'purge' -and $hasDoh -and (Test-Path $doh)) {
    foreach ($d in (Get-Content $doh -Raw | ConvertFrom-Json | ForEach-Object { $_ })) {
      if ($d.known) {
        Set-DnsClientDohServerAddress -ServerAddress $d.ip -DohTemplate $d.template -AllowFallbackToUdp $d.fallback -AutoUpgrade $d.upgrade
      } else {
        Remove-DnsClientDohServerAddress -ServerAddress $d.ip
      }
    }
  }
  Remove-Item $doh
  Remove-Proxy
  Clear-DnsClientCache
}
