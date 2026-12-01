# Builds the floating pet for Windows, and with -Start, starts it:
#
#   build.ps1 -OutDir <folder for DeskPets.exe> [-Start]
#
# Prints "built" when it compiled, "current" when the app was already built
# from this source. Uses the C# compiler and .NET Framework that come with
# Windows 10 and 11, so nothing needs installing.
param(
  [Parameter(Mandatory = $true)][string]$OutDir,
  [switch]$Start
)
$ErrorActionPreference = 'Stop'

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$source = Join-Path $here 'DeskPets.cs'
$manifest = Join-Path $here 'DeskPets.manifest'
$exe = Join-Path $OutDir 'DeskPets.exe'
$stamp = Join-Path $OutDir 'source.sha256'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'

if (-not (Test-Path $csc)) {
  [Console]::Error.WriteLine('The floating pet needs the .NET Framework 4.7.2 or later, which comes with Windows 10 and 11.')
  exit 3
}

$hash = (Get-FileHash $source -Algorithm SHA256).Hash + (Get-FileHash $manifest -Algorithm SHA256).Hash
$isCurrent = (Test-Path $exe) -and (Test-Path $stamp) -and ((Get-Content $stamp -Raw).Trim() -eq $hash)

if ($isCurrent) {
  Write-Output 'current'
} else {
  # A new build takes the place of the copy that is running.
  Get-Process -Name 'DeskPets' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -eq $exe } |
    Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 300
  New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

  $wpf = Join-Path $framework 'WPF'
  $references = @(
    "$wpf\PresentationCore.dll",
    "$wpf\PresentationFramework.dll",
    "$wpf\WindowsBase.dll",
    "$framework\System.Xaml.dll",
    "$framework\System.Windows.Forms.dll",
    "$framework\System.Drawing.dll",
    "$framework\System.Web.Extensions.dll"
  ) | ForEach-Object { "/reference:$_" }

  # The compiler's messages are not PowerShell errors: read them, don't stop on them.
  $ErrorActionPreference = 'Continue'
  $compiled = & $csc /nologo /target:winexe /optimize+ /platform:anycpu "/out:$exe" "/win32manifest:$manifest" $references $source 2>&1
  $ErrorActionPreference = 'Stop'
  if ($LASTEXITCODE -ne 0) {
    [Console]::Error.WriteLine("Building the floating pet failed:`n" + ($compiled | Out-String))
    exit 4
  }

  # Lets WPF redraw the pet sharply when it moves to a screen with another scale.
  $config = @'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <startup><supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.7.2" /></startup>
  <runtime><AppContextSwitchOverrides value="Switch.System.Windows.DoNotScaleForDpiChanges=false" /></runtime>
</configuration>
'@
  Set-Content -Path "$exe.config" -Value $config -Encoding UTF8
  Set-Content -Path $stamp -Value $hash -NoNewline
  Write-Output 'built'
}

if ($Start) {
  Start-Process -FilePath $exe -WorkingDirectory $OutDir
}
