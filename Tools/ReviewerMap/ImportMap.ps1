param(
    [string]$GameData = "${env:ProgramFiles(x86)}\Steam\steamapps\common\SCP Secret Laboratory\SCPSL_Data"
)
$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath "$GameData\level2")) { throw "找不到客户端 SCPSL_Data，请指定 -GameData" }
$venv = Join-Path $env:LOCALAPPDATA 'ReplayReviewer\map-import'
$python = Join-Path $venv 'Scripts\python.exe'
if (!(Test-Path -LiteralPath $python)) {
    py -3.11 -m venv $venv
    if ($LASTEXITCODE) { throw '需要 Python 3.11' }
}
& $python -m pip install --disable-pip-version-check UnityPy==1.25.4
if ($LASTEXITCODE) { throw 'UnityPy 安装失败' }
& $python "$PSScriptRoot\extract.py" $GameData
if ($LASTEXITCODE) { throw '地图资源导入失败' }
