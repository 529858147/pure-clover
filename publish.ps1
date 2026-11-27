<#
.SYNOPSIS
  发布 PureClover 正式版（单文件，依赖本机 .NET 9 桌面运行时）并安装到固定目录。

.EXAMPLE
  .\publish.ps1                       # 安装到 D:\soft\pure-clover，并创建开始菜单快捷方式
  .\publish.ps1 -InstallDir E:\tools\PureClover -NoShortcut
#>
param(
    [string]$InstallDir = 'D:\soft\pure-clover',
    [switch]$NoShortcut
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'publish'

dotnet publish (Join-Path $root 'src\PureClover\PureClover.csproj') -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:DebugType=None -o $out
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败' }

# 安装目录里的程序在运行（含托盘常驻）时文件被占用，无法覆盖
$running = Get-Process PureClover -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) }
# 注意：PowerShell 把中文弯引号也当作字符串定界符，提示文字里不要用
if ($running) { throw '安装目录中的 PureClover 正在运行（含后台运行），请先用左上角菜单的 [退出 PureClover] 退出后再执行' }

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item (Join-Path $out 'PureClover.exe') $InstallDir -Force
$exe = Join-Path $InstallDir 'PureClover.exe'

if (-not $NoShortcut) {
    $lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'PureClover.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($lnk)
    $shortcut.TargetPath = $exe
    $shortcut.WorkingDirectory = $InstallDir
    $shortcut.Description = 'PureClover 多标签资源管理器'
    $shortcut.Save()
    "已创建开始菜单快捷方式：$lnk"
}
"已安装：$exe（版本 $((Get-Item $exe).VersionInfo.ProductVersion)）"
