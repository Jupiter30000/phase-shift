@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -ExecutionPolicy RemoteSigned -File "%~dp0PhaseShift.ps1"
if errorlevel 1 (
  echo PhaseShift could not start. See the message above.
  pause
  exit /b 1
)
