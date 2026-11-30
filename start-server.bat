@echo off
chcp 65001 >nul
title GameServer-Kcp  (close this window or press Q to stop)
setlocal
set "REPO=C:\Users\30695\source\repos\GameServer-Kcp"
set "RUN=%TEMP%\gs-run"

echo [1/3] build...
cd /d "%REPO%"
dotnet build GameServer-Kcp\GameServer-Kcp.csproj -v m --nologo -nodeReuse:false
if errorlevel 1 goto fail

echo.
echo [2/3] copy to %RUN%
if exist "%RUN%" rmdir /s /q "%RUN%"
xcopy "GameServer-Kcp\bin\Debug\net10.0" "%RUN%" /e /i /y >nul
if errorlevel 1 goto fail

echo [3/3] run  -- close this window or press Q to stop
echo ============================================================
cd /d "%RUN%"
dotnet GameServer-Kcp.dll
echo ============================================================
echo server exited.
pause
goto :eof

:fail
echo.
echo BUILD OR COPY FAILED - read the messages above.
pause
