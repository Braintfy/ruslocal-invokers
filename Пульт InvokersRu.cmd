@echo off
chcp 65001 >nul
rem Пульт InvokersRu: собирает программу-пульт (если код менялся) и запускает её.
cd /d "%~dp0"
set "DOTNET=%~dp0work\dotnet-sdk-10.0.302\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"
"%DOTNET%" build "tools\InvokersRu.ControlPanel\InvokersRu.ControlPanel.csproj" -c Release -nologo -v q
if errorlevel 1 (
  echo Не удалось собрать пульт. Подробности выше.
  pause
  exit /b 1
)
start "" "tools\InvokersRu.ControlPanel\bin\Release\net10.0-windows\InvokersRu.ControlPanel.exe"
