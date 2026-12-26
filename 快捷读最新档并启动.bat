@echo off
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0noita-save.ps1" -Action quickload -Force -Launch
if errorlevel 1 pause
