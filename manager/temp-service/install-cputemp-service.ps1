#Requires -RunAsAdministrator
# Installs the automatic StrataCpuTemp service (runs as LocalSystem at boot)
# and the signed PawnIO driver it uses for CPU temperature access.
$ErrorActionPreference = 'Stop'
$svcName = 'StrataCpuTemp'
$svcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $svcDir 'strata-cputemp.exe'
$pawnSetup = Join-Path $svcDir 'PawnIO_setup.exe'
$dataDir = Join-Path $env:ProgramData 'Strata'
$outFile = Join-Path $dataDir 'cpu-temp.json'

if (-not (Test-Path -LiteralPath $exe)) { throw "not found: $exe" }

# 1. PawnIO driver (signed; LHM 0.9.6 uses it instead of the old WinRing0)
$pawnKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO'
$needPawn = -not (Test-Path $pawnKey)
if (-not $needPawn) {
  try {
    $ver = (Get-ItemProperty $pawnKey -ErrorAction Stop).DisplayVersion
    if ($ver) {
      $v = [Version]$ver
      if ($v -lt [Version]'2.0.0.0') { $needPawn = $true }
    }
  } catch { $needPawn = $true }
}
if ($needPawn) {
  if (-not (Test-Path -LiteralPath $pawnSetup)) { throw "not found: $pawnSetup (PawnIO_setup.exe is required)" }
  Write-Host 'Installing PawnIO driver...'
  $p = Start-Process -FilePath $pawnSetup -ArgumentList '-install' -Wait -PassThru
  Write-Host ('PawnIO setup exit code: ' + $p.ExitCode)
} else {
  Write-Host 'PawnIO driver already installed.'
}

# 2. Data directory: SYSTEM writes, Users read
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
& icacls.exe $dataDir /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' /T /C | Out-Null

# 3. Service (re)create
$old = Get-Service -Name $svcName -ErrorAction SilentlyContinue
if ($old) {
  Stop-Service -Name $svcName -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 900
  & sc.exe delete $svcName | Out-Null
  Start-Sleep -Milliseconds 700
}
# a rebuilt binary (strata-cputemp.new.exe) is swapped in after the old service released it
$newExe = Join-Path $svcDir 'strata-cputemp.new.exe'
if (Test-Path -LiteralPath $newExe) {
  Copy-Item -LiteralPath $newExe -Destination $exe -Force
  Remove-Item -LiteralPath $newExe -Force
}
New-Service -Name $svcName -BinaryPathName ('"' + $exe + '"') -DisplayName 'Strata CPU Temperature' -StartupType Automatic -Description 'Polls CPU temperature via LibreHardwareMonitor and writes %ProgramData%\Strata\cpu-temp.json for Strata Manager.' | Out-Null
& sc.exe failure $svcName reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null
Start-Service -Name $svcName
Start-Sleep -Seconds 4

$svc = Get-Service -Name $svcName
Write-Host ('Service: ' + $svc.Name + ' status=' + $svc.Status + ' start=' + $svc.StartType)
if (Test-Path -LiteralPath $outFile) {
  Write-Host ('State: ' + (Get-Content -LiteralPath $outFile -Raw))
} else {
  Write-Host 'State file not created yet; check C:\ProgramData\Strata\cpu-temp.log'
}
$log = Join-Path $dataDir 'cpu-temp.log'
if (Test-Path -LiteralPath $log) {
  Write-Host 'Recent log:'
  Get-Content -LiteralPath $log -Tail 5
}
