#Requires -RunAsAdministrator
# Stops and removes the StrataCpuTemp service. PawnIO driver is left installed.
$ErrorActionPreference = 'SilentlyContinue'
$svcName = 'StrataCpuTemp'
$svc = Get-Service -Name $svcName
if ($svc) {
  Stop-Service -Name $svcName -Force
  Start-Sleep -Milliseconds 700
  & sc.exe delete $svcName | Out-Null
  Write-Host ('Removed service ' + $svcName)
} else {
  Write-Host ('Service ' + $svcName + ' is not installed')
}
