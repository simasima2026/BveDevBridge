@echo off
where py >nul 2>&1
if errorlevel 1 goto python
py -3 "%~dp0bve_cli.py" %*
exit /b %errorlevel%
:python
python "%~dp0bve_cli.py" %*
exit /b %errorlevel%
