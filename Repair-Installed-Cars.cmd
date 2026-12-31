@echo off
title ASTRA Converter - Repair Installed Cars
echo ========================================================================
echo   ASTRA Converter: Repairing Installed Mafia II Vehicles
echo   (Fixes 0x014B0710 crash: SlotRam, unique Root hashes, stock wheel slots)
echo ========================================================================
echo.
start "" /wait /b "%~dp0app\ASTRA-Converter.exe" --cli repair-installed
set RC=%ERRORLEVEL%
echo.
if %RC% EQU 0 (
    echo [OK] All installed cars repaired cleanly! You can now launch Mafia II.
) else (
    echo [ERROR] Repair exited with code %RC%. Make sure Mafia II is closed and approve the UAC prompt.
)
echo.
pause
exit /b %RC%
