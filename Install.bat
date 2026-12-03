@echo off
rem Installs this build into C:\Portable Program Files\TaskbarNet and restarts the meter.
rem Windows asks for administrator permission once. Details are written to install.log here.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1"
