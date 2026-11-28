@chcp 65001 >nul
@echo off
rem ============================================================
rem  Emby Remote Player · 一键启动入口（仓库唯一入口文件）
rem  双击运行：增量构建（无改动时约 2 秒）→ 启动应用。
rem ============================================================
setlocal
cd /d "%~dp0"

echo [启动] 正在增量构建...
dotnet build src\EmbyRemotePlayer\EmbyRemotePlayer.csproj -c Release --nologo -v q
if errorlevel 1 goto :fail

start "" "artifacts\bin\EmbyRemotePlayer\release\EmbyRemotePlayer.exe"
exit /b 0

:fail
echo.
echo [错误] 构建失败：请确认已安装 .NET 8 SDK，或检查网络连接。
pause
exit /b 1
