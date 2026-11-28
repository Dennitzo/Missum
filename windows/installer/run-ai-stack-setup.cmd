@echo off
rem Runs install-ai-stack.ps1 without a window for the Missum installer and records its exit code in
rem <status folder>\exit-code.txt - also when PowerShell itself fails - so the installer knows it ended.
rem   %1 status folder   %2 optional components (speech,image)
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0install-ai-stack.ps1" -StatusDirectory "%~1" -Components "%~2"
> "%~1\exit-code.txt" echo %ERRORLEVEL%
