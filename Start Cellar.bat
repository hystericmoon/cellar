@echo off
cd /d "%~dp0"
where python >nul 2>&1
if %errorlevel%==0 (
  python cellar.py
  goto :eof
)
where py >nul 2>&1
if %errorlevel%==0 (
  py -3 cellar.py
  goto :eof
)
echo Python 3 is needed to run Cellar from source.
echo Install Python from https://www.python.org/downloads/ or download the Cellar Windows installer.
pause
