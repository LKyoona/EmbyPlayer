@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0" || exit /b 1
set "APP=artifacts\bin\EmbyRemotePlayer\release\EmbyRemotePlayer"
set "PROJECT=src\EmbyRemotePlayer\EmbyRemotePlayer.csproj"

where dotnet >nul 2>&1
if errorlevel 1 goto :no_sdk
echo [启动] 正在检查更新，完成后自动打开播放器…
dotnet build "%PROJECT%" -c Release --nologo -v q
if errorlevel 1 goto :build_failed
if not exist "%APP%.exe" goto :missing_output

:launch
start "" "%APP%.exe"
if errorlevel 1 goto :launch_failed
exit /b 0

:no_sdk
echo [启动失败] 未找到 dotnet。请安装 .NET 8 SDK 后重试。
goto :fail
:build_failed
echo [启动失败] 构建失败。请查看上面的错误；如提示文件被占用，请先退出播放器。
goto :fail
:missing_output
echo [启动失败] 构建完成，但未找到播放器程序。
goto :fail
:launch_failed
echo [启动失败] 无法打开播放器程序。
:fail
pause
exit /b 1
