@echo off
setlocal
cd /d "%~dp0"
where poetry >nul 2>nul
if errorlevel 1 (
    echo Poetry is required. Install Python 3.12 and Poetry, then run poetry install.
    pause
    exit /b 1
)
poetry run python scripts/fab_launcher.py
if errorlevel 1 pause
