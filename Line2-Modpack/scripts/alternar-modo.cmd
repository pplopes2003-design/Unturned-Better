@echo off
rem Atalho que evita bloqueio de politica de scripts do PowerShell.
rem Uso: alternar-modo.cmd Mod   |   alternar-modo.cmd Normal   |   alternar-modo.cmd Status
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0alternar-modo.ps1" -Modo %1
