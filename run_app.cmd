@echo off
cd /d "%~dp0"
set "EXE=AirMouseApp\bin\Release\net10.0-windows10.0.22621.0\AirMouseStudio.exe"
if exist "%EXE%" (
    start "" "%EXE%"
) else (
    dotnet run --project AirMouseApp\AirMouseApp.csproj -c Release
)
