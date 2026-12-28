# 打包 Windows x64 自包含单文件 Release 压缩包（用户电脑无需预装 .NET 运行时）。
# 用法：
#   powershell -ExecutionPolicy Bypass -File scripts/publish-win-x64.ps1
#   powershell -ExecutionPolicy Bypass -File scripts/publish-win-x64.ps1 -Version v0.1.0
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$Version = ""
)

$ErrorActionPreference = 'Stop'

# 仓库根目录（脚本位于 scripts/ 下）
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot 'src\AISalon.App\AISalon.App.csproj'
$publishDir = Join-Path $repoRoot 'artifacts\publish\win-x64'
$zipName = if ([string]::IsNullOrWhiteSpace($Version)) { 'AISalon-win-x64.zip' } else { "AISalon-$Version-win-x64.zip" }
$zipPath = Join-Path $repoRoot ('artifacts\' + $zipName)

# 清理旧的发布目录，避免残留旧 DLL 被打进压缩包
if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

Write-Host "正在发布自包含单文件版本到 $publishDir ..."
# 关闭裁剪（WPF 与 MCP JSON 反射序列化依赖完整类型元数据）；原生库（SQLite 等）随包嵌入并在首启时自解压。
dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:PublishTrimmed=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败（退出码 $LASTEXITCODE）"
}

# 清理可能残留的符号文件
Get-ChildItem $publishDir -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force

if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

$zipInfo = Get-Item $zipPath
$exeInfo = Get-Item (Join-Path $publishDir 'AISalon.exe')
Write-Host ("打包完成: " + $zipInfo.FullName)
Write-Host ("AISalon.exe 大小: {0:N2} MB；压缩包大小: {1:N2} MB" -f ($exeInfo.Length / 1MB), ($zipInfo.Length / 1MB))
Write-Host ("发布目录内文件: " + ((Get-ChildItem $publishDir | Select-Object -ExpandProperty Name) -join ', '))
