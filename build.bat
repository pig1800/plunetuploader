@echo off
rem Builds publish\PlunetUploader.exe (one file, ~350 KB, needs the .NET 10 Desktop Runtime).
rem   build.bat standalone  -> one ~47 MB exe that runs without any .NET installed
cd /d "%~dp0"
if /i "%1"=="standalone" (
  dotnet publish PlunetUploader\PlunetUploader.csproj -c Release -o publish --self-contained true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true || goto :err
) else (
  dotnet publish PlunetUploader\PlunetUploader.csproj -c Release -o publish || goto :err
)
echo.
echo Done: %~dp0publish\PlunetUploader.exe
exit /b 0
:err
echo BUILD FAILED
exit /b 1
