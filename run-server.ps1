# 启动服务端（编译 → 复制到临时目录 → 打开一个独立控制台窗口运行）
#
# 为什么要复制到临时目录：直接在仓库 bin 里跑会锁住
#   GameServer-Kcp\bin\Debug\net10.0\GameServer-Kcp.dll
# 之后 dotnet build / VS 编译就会报「文件被 .NET Host 锁定，超出重试计数」。
#
# 怎么停？直接关掉那个控制台窗口，或在窗口里按 Q。
# （想纯命令行停也行：powershell -ExecutionPolicy Bypass -File .\run-server.ps1 -Stop）
#
# 用法：powershell -ExecutionPolicy Bypass -File .\run-server.ps1

param([switch]$Stop)

$ErrorActionPreference = 'Stop'
$repo   = 'C:\Users\30695\source\repos\GameServer-Kcp'
$proj   = Join-Path $repo 'GameServer-Kcp\GameServer-Kcp.csproj'
$runDir = Join-Path $env:TEMP 'gs-run'
$runDll = Join-Path $runDir 'GameServer-Kcp.dll'

# 0) -Stop：只停掉由本脚本起的实例（命令行里带 gs-run 的 dotnet），不碰 IDE
$old = Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'" |
       Where-Object { $_.CommandLine -like '*gs-run*GameServer-Kcp.dll*' }
foreach ($p in $old) {
    Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    Write-Host "已停掉服务端（PID $($p.ProcessId)）"
}
if ($Stop) { return }

# 1) 编译（此时 bin 没被占用）
Write-Host '编译中…'
dotnet build $proj -v m --nologo -nodeReuse:false
if ($LASTEXITCODE -ne 0) { throw '编译失败，服务端没有启动' }

# 2) 复制产物到临时目录
Remove-Item $runDir -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $repo 'GameServer-Kcp\bin\Debug\net10.0') $runDir -Recurse

# 3) 在新控制台窗口里启动：窗口里能看到服务器日志，关窗口或按 Q 就停
$p = Start-Process -FilePath 'dotnet' -ArgumentList "`"$runDll`"" `
    -WorkingDirectory $runDir -PassThru
Start-Sleep -Seconds 2

if (netstat -ano -p UDP | Select-String ':9000') {
    Write-Host "服务端已启动（PID $($p.Id)），UDP 9000 监听中。"
    Write-Host "停止方法：关闭那个新开的控制台窗口，或在窗口里按 Q。"
} else {
    Write-Host "服务端没起来，看那个新开的控制台窗口里的报错。"
}
