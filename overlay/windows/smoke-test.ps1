# Builds the Windows floating pet, starts it, and talks to it the way the
# plugin does (hooks/floating.ts): token checks, a pet's pictures, moods,
# helpers, a session ending, and quitting. Saves what it drew to -Artifacts.
#
#   pwsh overlay/windows/smoke-test.ps1 -Artifacts <folder>
#
# Runs in CI (.github/workflows/windows-overlay.yml). Exits non-zero on the
# first thing that doesn't behave.
param([string]$Artifacts = (Join-Path ([IO.Path]::GetTempPath()) 'desk-pets-smoke'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent (Split-Path -Parent $here)
$folder = Join-Path $env:USERPROFILE '.claude\desk-pets'
$app = Join-Path $folder 'DeskPets'
$info = Join-Path $folder 'overlay.json'
New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

function Fail([string]$why) {
  Write-Host "::error::$why"
  exit 1
}

function Check([bool]$isTrue, [string]$what) {
  if (-not $isTrue) { Fail $what }
  Write-Host "ok - $what"
}

# --- Build and start, with the Windows PowerShell people have (as the plugin runs it).
Remove-Item -Force -ErrorAction SilentlyContinue $info
$built = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $here 'build.ps1') -OutDir $app -Start 2>&1
Write-Host ($built | Out-String)
Check ($LASTEXITCODE -eq 0) 'build.ps1 compiles DeskPets.cs and starts it'
Check (($built | Out-String) -match 'built') 'a first build says "built"'

$again = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $here 'build.ps1') -OutDir $app 2>&1
Check (($again | Out-String) -match 'current') 'a second build of the same source says "current"'

$waited = 0
while (-not (Test-Path $info) -and $waited -lt 200) {
  Start-Sleep -Milliseconds 100
  $waited++
}
Check (Test-Path $info) 'the app writes overlay.json'
$address = Get-Content $info -Raw | ConvertFrom-Json
$base = "http://127.0.0.1:$($address.port)"

function Send([string]$method, [string]$path, $body, [hashtable]$headers = @{ 'X-Desk-Pets-Token' = $address.token }) {
  $request = @{ Uri = "$base$path"; Method = $method; Headers = $headers; SkipHttpErrorCheck = $true; TimeoutSec = 20 }
  if ($null -ne $body) {
    $request.Body = [Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Depth 10 -Compress))
    $request.ContentType = 'application/json'
  }
  return Invoke-WebRequest @request
}

# --- Only the plugin may talk to it.
Check ((Send GET '/ping' $null).StatusCode -eq 200) 'GET /ping with the token answers 200'
Check ((Send GET '/ping' $null @{}).StatusCode -eq 403) 'a request without the token is refused'
Check ((Send GET '/ping' $null @{ 'X-Desk-Pets-Token' = 'wrong' }).StatusCode -eq 403) 'a wrong token is refused'
$fromPage = @{ 'X-Desk-Pets-Token' = $address.token; Origin = 'https://example.com' }
Check ((Send GET '/ping' $null $fromPage).StatusCode -eq 403) 'a request from a web page is refused'

# --- A pet drawn here, as PNG, so this checks the drawing whatever codecs the machine has.
function Picture([int]$width, [int]$height, [scriptblock]$draw) {
  $bitmap = New-Object System.Drawing.Bitmap $width, $height
  $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
  $graphics.SmoothingMode = 'AntiAlias'
  & $draw $graphics
  $graphics.Dispose()
  $stream = New-Object System.IO.MemoryStream
  $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
  $bitmap.Dispose()
  return [Convert]::ToBase64String($stream.ToArray())
}
$orange = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 217, 119, 87))
$still = Picture 192 208 { param($g) $g.FillEllipse($orange, 36, 30, 120, 170) }
$wave = Picture 360 160 { param($g) $g.FillRectangle($orange, 20, 20, 140, 120); $g.FillEllipse($orange, 200, 10, 140, 140) }
$pet = @{
  key = 'smoke:1'; name = 'Smoke'; still = $still
  hands = @(@{ cx = 60; cy = 130; rx = 16; ry = 14 }, @{ cx = 132; cy = 130; rx = 16; ry = 14 })
  clips = @{ waving = @(@{ frames = 2; box = @{ x = 6; y = 60; w = 180; h = 160 }; webp = $wave }) }
}
$state = @{ session = 's1'; seq = 1; name = 'Smoke'; line = 'Typing away'; anim = 'typing'; part = 0; pet = 'smoke:1'; helpers = @('Read the docs', 'Write tests') }

Check ((Send POST '/state' $state).StatusCode -eq 409) 'a state for a pet it has never seen asks for the pet (409)'
Check ((Send POST '/pet' $pet).StatusCode -eq 204) 'it takes the pet'
Check ((Send POST '/state' $state).StatusCode -eq 204) 'then it takes the state'

function Snapshot([string]$name) {
  Start-Sleep -Milliseconds 600
  $answer = Send GET '/snapshot' $null
  Check ($answer.StatusCode -eq 200) "GET /snapshot works ($name)"
  Write-Host $answer.Content
  $file = Join-Path $Artifacts "$name.png"
  Copy-Item (Join-Path $folder 'snapshot.png') $file -Force
  $picture = [System.Drawing.Bitmap]::FromFile($file)
  $drawn = 0
  for ($x = 0; $x -lt $picture.Width; $x += 4) {
    for ($y = 0; $y -lt $picture.Height; $y += 4) {
      if ($picture.GetPixel($x, $y).A -gt 0) { $drawn++ }
    }
  }
  $picture.Dispose()
  Check ($drawn -gt 200) "the window shows the pet ($($name): $drawn sampled pixels drawn)"
  return $answer.Content
}
$typing = Snapshot 'typing-with-helpers'
Check ($typing -match 'visible=True') 'the window is shown'

$waving = $state.Clone()
$waving.seq = 2; $waving.anim = 'waving'; $waving.line = 'Has a question for you'; $waving.helpers = @()
Check ((Send POST '/state' $waving).StatusCode -eq 204) 'a clip mood is taken'
Snapshot 'waving' | Out-Null

$stale = $state.Clone()
$stale.seq = 1; $stale.line = 'stale'
Check ((Send POST '/state' $stale).StatusCode -eq 204) 'an older state is taken quietly (and ignored)'

Check ((Send POST '/bye' @{ session = 's1' }).StatusCode -eq 204) 'a session ending is taken'
Snapshot 'resting' | Out-Null

# --- A real pet's WebP pictures: needs Webp Image Extensions, which a server may not have.
$clawde = Join-Path $root 'pets\clawde'
$real = @{
  key = 'clawde:real'; name = 'Clawde'; hands = @(); clips = @{}
  still = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $clawde 'still.webp')))
}
$answer = Send POST '/pet' $real
if ($answer.StatusCode -eq 415) {
  Write-Host "::warning::This machine can't read WebP, so real pets need Webp Image Extensions here: $($answer.Content)"
} else {
  Check ($answer.StatusCode -eq 204) 'it reads a real pet''s WebP still'
  $clawdeState = @{ session = 's2'; seq = 1; name = 'Clawde'; line = 'Ready when you are'; anim = 'idle'; part = 0; pet = 'clawde:real'; helpers = @() }
  Check ((Send POST '/state' $clawdeState).StatusCode -eq 204) 'and shows it'
  Snapshot 'clawde' | Out-Null
}

# --- Quitting.
$process = Get-Process -Name 'DeskPets' -ErrorAction SilentlyContinue | Select-Object -First 1
Check ((Send POST '/quit' $null).StatusCode -eq 204) 'POST /quit is taken'
$waited = 0
while ((Test-Path $info) -and $waited -lt 50) {
  Start-Sleep -Milliseconds 100
  $waited++
}
Check (-not (Test-Path $info)) 'quitting removes overlay.json'
if ($null -ne $process) {
  Check ($process.WaitForExit(5000)) 'the app exits'
}
Write-Host 'All checks passed.'
