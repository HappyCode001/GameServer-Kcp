# 启动服务端（推荐用这个，而不是 dotnet run）
#
# 为什么要从临时目录跑：直接 dotnet run / dotnet <仓库里的 dll> 会锁住
#   GameServer-Kcp\bin\Debug\net10.0\GameServer-Kcp.dll
# 之后你或 IDE 再 dotnet build 就会报「文件被 .NET Host 锁定，超出重试计数」。
# 这个脚本先编译、再把产物复制到 %TEMP%\gs-run 运行，仓库 bin 目录始终可写。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File .\run-server.ps1          # 编译 + 重启
#   powershell -ExecutionPolicy Bypass -File .\run-server.ps1 -Stop    # 只停服务端

param([switch]$Stop)

$ErrorActionPreference = 'Stop'
$repo    = 'C:\Users\30695\source\repos\GameServer-Kcp'
$proj    = Join-Path $repo 'GameServer-Kcp\GameServer-Kcp.csproj'
$runDir  = Join-Path $env:TEMP 'gs-run'
$runDll  = Join-Path $runDir 'GameServer-Kcp.dll'

# 1) 停掉上一次由本脚本启动的实例：只认「命令行里带 gs-run 的 dotnet 进程」，
#    不按进程名杀，避免误杀 IDE / VBCSCompiler / 你自己另开的服务端
$old = Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'" |
       Where-Object { $_.CommandLine -like '*gs-run*GameServer-Kcp.dll*' }
foreach ($p in $old) {
    Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    Write-Host "已停掉旧服务端（PID $($p.ProcessId)）"
}
if ($Stop) { Write-Host '服务端已停止'; return }

# 2) 编译（此时 bin 不再被占用）
Write-Host '编译中…'
dotnet build $proj -v m --nologo -nodeReuse:false
if ($LASTEXITCODE -ne 0) { throw '编译失败，服务端没有启动' }

# 3) 复制产物到临时目录再运行
Remove-Item $runDir -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $repo 'GameServer-Kcp\bin\Debug\net10.0') $runDir -Recurse

# 4) 启动（日志同时写 %TEMP%\gs-out.log / gs-err.log）
$p = Start-Process -FilePath 'dotnet' `
    -ArgumentList $runDll `
    -RedirectStandardOutput (Join-Path $env:TEMP 'gs-out.log') `
    -RedirectStandardError  (Join-Path $env:TEMP 'gs-err.log') `
    -WindowStyle Hidden -PassThru
Start-Sleep -Seconds 2

$udp = netstat -ano -p UDP | Select-String ':9000'
if ($udp) {
    Write-Host "服务端已启动（PID $($p.Id)），UDP 9000 监听中"
    Write-Host "日志：$env:TEMP\gs-out.log"
} else {
    Write-Host "服务端未能监听 9000，看 $env:TEMP\gs-err.log"
}
