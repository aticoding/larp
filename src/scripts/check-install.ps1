# Checks what install would do on this PC without changing anything or needing admin rights. It loads larp.exe, prints
# the probe part of the install .cmd (Adapt.Plan) and the DPI tool services install would stop, and checks the message
# for each kind of log the .cmd can leave (Adapt.Problem).
# With -DryRun it also checks that the installed winws accepts all strategies at once. This needs one UAC prompt.
# Run: powershell -NoProfile -ExecutionPolicy Bypass -File src\scripts\check-install.ps1 [-Exe larp.exe] [-DryRun]
param([string]$Exe = (Join-Path $PSScriptRoot '..\..\larp.exe'), [switch]$DryRun)
$ErrorActionPreference = 'Stop'
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path $Exe))
$flags = [Reflection.BindingFlags]'Static, Public, NonPublic'
$adapt = $asm.GetType('Larp.Adapt'); $service = $asm.GetType('Larp.Service')
[string]$dir = Join-Path ([IO.Path]::GetTempPath()) ('larp-check-' + [guid]::NewGuid())
New-Item -ItemType Directory $dir | Out-Null
$failed = 0
function Assert-That([bool]$ok, [string]$what) {
  if ($ok) { "ok    $what" } else { "FAIL  $what"; $script:failed++ }
}

try {
  $create = [Func[string, Collections.Generic.IEnumerable[string]]] { param($a) , [string[]]@("CREATE $a") }
  $lines = $adapt.GetMethod('Plan', $flags).Invoke($null, @($dir, 'C:\z\winws.exe', $create))
  '--- install .cmd, probe part'
  $lines
  '---'
  $text = $lines -join "`n"
  $count = $adapt.GetField('Strategies', $flags).GetValue($null).Length
  $dry = @($lines | Where-Object { $_ -match '--dry-run' })
  $asks = @($lines | Where-Object { $_ -match '^start "" /b curl\.exe' })
  $labels = @($lines | Where-Object { $_ -match '^:' })
  if ($DryRun) {
    $winws = Join-Path $env:LOCALAPPDATA 'larp\winws\winws.exe'
    $out = Join-Path $dir 'dry-run.txt'
    $cmd = Join-Path $dir 'dry-run.cmd'
    $call = $dry[0] -replace '^"[^"]*" --dry-run (.*) >nul 2>&1 \|\|.*$', "`"$winws`" --dry-run `$1 >`"$out`" 2>&1"
    # (winws refuses to run beside a copy with the same filter, so larp's service is off meanwhile)
    $wasOn = (Get-Service larp -ErrorAction SilentlyContinue).Status -eq 'Running'
    Set-Content -Encoding ascii $cmd (@('@echo off', 'sc stop larp >nul 2>&1', 'ping -n 3 127.0.0.1 >nul', $call, ">>`"$out`" echo exit %errorlevel%") + @(if ($wasOn) { 'sc start larp >nul 2>&1' }))
    Start-Process (Resolve-Path $Exe) -ArgumentList "--run `"$cmd`"" -Verb RunAs -Wait
    '--- winws --dry-run, all strategies in one winws'
    $said = @(Get-Content $out)
    $said
    Assert-That ($said[-1] -eq 'exit 0' -and ($said -match "we have $count user defined desync profile")) "winws takes all $count strategies, one profile each"
  }
  Assert-That ($dry.Count -eq 1) 'one winws runs every strategy (checked by --dry-run first)'
  Assert-That ($asks.Count -eq $count) "$count curls ask at once, one per strategy"
  $addresses = @($asks | ForEach-Object { [regex]::Match($_, '--resolve [^:]+:443:(\S+)').Groups[1].Value })
  Assert-That (($addresses | Sort-Object -Unique).Count -eq $count) 'each curl asks a different address'
  Assert-That (@($addresses | Where-Object { $dry[0] -notmatch "--ipset-ip=$([regex]::Escape($_)) " }).Count -eq 0) "each address has its strategy's profile in winws"
  Assert-That ($labels.Count -eq ($labels | Sort-Object -Unique).Count) 'no label is defined twice'
  $gotos = [regex]::Matches($text, 'goto (\w+)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
  Assert-That (@($gotos | Where-Object { ":$_" -notin $labels }).Count -eq 0) 'every goto has its label'
  Assert-That ($text -match '--ssl-no-revoke') 'curl does not fail on a blocked certificate revocation check'
  Assert-That (@($lines | Where-Object { $_ -like 'CREATE *' }).Count -eq $count + 2) 'each strategy, WARP and the last resort create the service'
  $none = [array]::IndexOf([string[]]$lines, ':none')
  Assert-That ($none -ge 0 -and $lines[$none + 1] -match 'warp\.ps1" set ' -and $lines[$none + 2] -match 'goto warp$') 'when no strategy gets through, WARP is tried before giving up'
  Assert-That ((Test-Path (Join-Path $dir 'warp\warp.ps1')) -and (Test-Path (Join-Path $dir 'warp\wireguard-amd64-1.1.1.msi'))) 'warp.ps1 and the WireGuard installer are written for it'

  $order = $adapt.GetMethod('Order', $flags)
  $all = 0..($count - 1) -join ','
  Assert-That (($order.Invoke($null, @([Nullable[int]]$null)) -join ',') -eq $all) 'an unknown provider gets the strategies as listed'
  foreach ($c in @(@(34984, '0,1,4'), @(20978, '8,5'), @(15924, '6,7'), @(12735, ''))) {
    $o = $order.Invoke($null, @([Nullable[int]]$c[0]))
    $whole = ($o | Sort-Object) -join ',' -eq $all
    Assert-That ($whole -and (($o[0..($c[1].Split(',').Count - 1)] -join ',') -eq $c[1] -or $c[1] -eq '')) "AS$($c[0]) tries $($c[1]) first, then the rest, each once"
  }
  "--- this PC's provider: AS$($adapt.GetMethod('Asn', $flags).Invoke($null, @()))"

  '--- other DPI tools this install would stop'
  $rivals = $service.GetMethod('RivalServices', $flags).Invoke($null, @())
  if ($rivals.Count) { $rivals } else { '(none)' }
  "--- ARM Windows: $($service.GetMethod('OnArm', $flags).Invoke($null, @()))"

  $problem = $adapt.GetMethod('Problem', $flags)
  $cases = @(
    @('got through', "ip 1.2.3.4`r`nnone 000`r`n0 000`r`n1 200", '1', $null),
    @('not blocked here', "ip 1.2.3.4`r`nnone 200`r`n0 200", '0', $null),
    @('dns still lies', "ip 1.2.3.4`r`ndns lies`r`nnone 000`r`n0 200", '0', 'DNS still gives'),
    @('dns fixed', "ip 1.2.3.4`r`ndns ok`r`nnone 000`r`n0 200", '0', $null),
    @('nothing got through', "ip 1.2.3.4`r`nnone 000`r`n0 000`r`n1 000`r`n2 000", 'none', 'no strategy got through'),
    @('winws refused', "ip 1.2.3.4`r`nnone 000`r`nwinws bad", 'none', 'winws could not run'),
    @('winws stopped at once', "ip 1.2.3.4`r`nnone 000`r`nwinws exited", 'none', 'winws could not run'),
    @('WARP got through', "ip 1.2.3.4`r`nnone 000`r`n0 000`r`nwarp 200", 'warp', 'Cloudflare WARP'),
    @('offline', 'ip none', 'none', 'offline')
  )
  foreach ($c in $cases) {
    Set-Content -Encoding ascii (Join-Path $dir 'probe.txt') $c[1]
    Set-Content -Encoding ascii (Join-Path $dir 'strategy.txt') "$($c[2]) "
    $got = $problem.Invoke($null, @($dir))
    $ok = if ($c[3]) { "$got" -like "*$($c[3])*" } else { $null -eq $got }
    Assert-That $ok "message when $($c[0]): $(if ($got) { $got } else { '(none)' })"
  }
  Remove-Item (Join-Path $dir 'strategy.txt')
  Assert-That ("$($problem.Invoke($null, @($dir)))" -eq 'install did not finish') 'a .cmd cut short is not read as done'
} finally {
  Remove-Item -Recurse -Force $dir
}
if ($failed) { "$failed check(s) failed"; exit 1 }
'all checks passed'
