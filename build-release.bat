@echo off
setlocal
where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET 8 SDK not found.
  echo Install .NET 8 SDK from https://dotnet.microsoft.com/download/dotnet/8.0 and run this file again.
  pause
  exit /b 1
)
dotnet restore PCMonitorLite.csproj
if errorlevel 1 goto failed
dotnet publish PCMonitorLite.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true
if errorlevel 1 goto failed
echo.
echo Build complete. EXE:
echo bin\Release\net8.0-windows\win-x64\publish\PCMonitorLite.exe
pause
exit /b 0
:failed
echo.
echo Build failed. Copy the error text and send it here.
pause
exit /b 1