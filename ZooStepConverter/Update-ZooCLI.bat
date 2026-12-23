@echo off
rem Double-click helper: runs Update-ZooCLI.ps1 from the same folder.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-ZooCLI.ps1"
pause
