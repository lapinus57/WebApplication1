@echo off
rem Compile FileTrace et met FileTrace.exe dans C:\TOOLS\trace (ou dans le dossier passe en parametre).
setlocal
set "DEST=%~1"
if "%DEST%"=="" set "DEST=C:\TOOLS\trace"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo Le SDK .NET 8 est introuvable. Installez-le depuis https://dotnet.microsoft.com/download/dotnet/8.0
  pause
  exit /b 1
)

echo Compilation de FileTrace vers "%DEST%"...
dotnet publish "%~dp0FileTrace.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%DEST%"
if errorlevel 1 (
  echo.
  echo ECHEC de la compilation : voir les messages ci-dessus.
  pause
  exit /b 1
)

del /q "%DEST%\*.pdb" 2>nul
echo.
echo Termine : "%DEST%\FileTrace.exe"
pause
