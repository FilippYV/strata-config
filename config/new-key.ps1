param(
  [Parameter(Mandatory = $true)][string]$Path
)

# Creates a random API key once. The engine and opencode/manager read the same file.
if (Test-Path -LiteralPath $Path) { exit 0 }

$dir = Split-Path -Parent $Path
if ($dir -and -not (Test-Path -LiteralPath $dir)) {
  New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

$bytes = New-Object byte[] 32
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$key = 'sk-strata-' + (($bytes | ForEach-Object { $_.ToString('x2') }) -join '')
[System.IO.File]::WriteAllText($Path, $key)
Write-Host "[key] created $Path"
