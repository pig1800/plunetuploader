@echo off
rem Runs the .NET tests against a fake Plunet built from the newest capture (needs the Python .venv one level up).
cd /d "%~dp0"
dotnet build PlunetUploader.Tests\PlunetUploader.Tests.csproj -c Release || exit /b 1
..\.venv\Scripts\python.exe ..\tests\dotnet_fake_server.py
