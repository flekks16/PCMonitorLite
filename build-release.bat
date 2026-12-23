@echo off
setlocal
where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET SDK not found.
  echo Install .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and run this file again.
  pause
  exit /b 1
)
dotnet --list-sdks | findstr /R "^10\.0\." >nul
if errorlevel 1 (
  echo .NET 10 SDK not found.
  echo Install .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and run this file again.
  pause
  exit /b 1
)
dotnet restore PCMonitorLite.csproj
if errorlevel 1 goto failed
dotnet publish PCMonitorLite.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true
if errorlevel 1 goto failed
echo.
echo Build complete. EXE:
echo bin\Release\net10.0-windows\win-x64\publish\flekks.exe
pause
exit /b 0
:failed
echo.
echo Build failed. Copy the error text and send it here.
pause
exit /b 1