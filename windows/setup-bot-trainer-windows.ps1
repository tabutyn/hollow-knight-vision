param(
  [string]$Python = $env:HKV_BOT_PYTHON,
  [ValidateSet('auto', 'cpu', 'cu126')][string]$TorchBuild = 'auto'
)

$ErrorActionPreference = 'Stop'
if (-not $Python) {
  $command = Get-Command python.exe -ErrorAction SilentlyContinue
  if (-not $command) { throw 'Install Python 3.11 or 3.12, or pass -Python with its executable path.' }
  $Python = $command.Source
}
$botSource = Join-Path $PSScriptRoot 'BotPython'
if (-not (Test-Path -LiteralPath $botSource -PathType Container)) {
  $botSource = Join-Path $PSScriptRoot '..\macos\BotPython'
}
$root = (New-Item -ItemType Directory -Force -Path (Join-Path $env:LOCALAPPDATA 'HollowKnightVision\bot-v1\runtime')).FullName

function Install-BotRuntime([string]$Build) {
  $folder = if ($Build -eq 'cpu') { '.bot-venv' } else { '.bot-venv-cu126' }
  $venv = Join-Path $root $folder
  $botPython = Join-Path $venv 'Scripts\python.exe'
  if (-not (Test-Path -LiteralPath $botPython -PathType Leaf)) {
    & $Python -m venv $venv
    if ($LASTEXITCODE -ne 0) { throw "Could not create the $Build bot environment." }
  }
  & $botPython -m pip install --index-url "https://download.pytorch.org/whl/$Build" "torch==2.8.0+$Build"
  if ($LASTEXITCODE -ne 0) { throw "Could not install the $Build PyTorch wheel." }
  if ($Build -eq 'cu126') {
    & $botPython -B -c "import torch; x=torch.ones((32,32),device='cuda'); assert (x@x).sum().item()==32768; print(torch.cuda.get_device_name())"
    if ($LASTEXITCODE -ne 0) { throw 'The CUDA wheel could not execute a policy matrix multiplication.' }
  }
  & $botPython -m pip install -r (Join-Path $botSource 'requirements.txt')
  if ($LASTEXITCODE -ne 0) { throw 'Could not install the bot training dependencies.' }
  & $botPython -m pip check
  if ($LASTEXITCODE -ne 0) { throw 'The bot training environment has incompatible dependencies.' }
  & $botPython -B (Join-Path $botSource 'train_hacker_gym.py') --help | Out-Null
  if ($LASTEXITCODE -ne 0) { throw 'The Windows Gym trainer cannot start.' }
}

$mutex = [Threading.Mutex]::new($false, 'Local\HollowKnightVisionBotTrainerSetup')
$held = $false
try {
  try { $held = $mutex.WaitOne() } catch [Threading.AbandonedMutexException] { $held = $true }
  $build = $TorchBuild
  if ($build -eq 'auto') {
    $build = 'cpu'
    $nvidia = Get-Command nvidia-smi.exe -ErrorAction SilentlyContinue
    if ($nvidia) {
      $names = & $nvidia.Source --query-gpu=name --format=csv,noheader 2>$null
      if ($LASTEXITCODE -eq 0 -and $names) { $build = 'cu126' }
    }
  }
  try { Install-BotRuntime $build }
  catch {
    if ($TorchBuild -ne 'auto' -or $build -ne 'cu126') { throw }
    Write-Warning "CUDA bot setup failed. Using CPU. $($_.Exception.Message)"
    $build = 'cpu'
    Install-BotRuntime $build
  }
  $selection = Join-Path $root 'cu126-selected'
  if ($build -eq 'cu126') { [IO.File]::Open($selection, [IO.FileMode]::OpenOrCreate).Dispose() }
  else { [IO.File]::Delete($selection) }
  Write-Host "Windows bot training runtime selected $build."
} finally {
  if ($held) { $mutex.ReleaseMutex() }
  $mutex.Dispose()
}
