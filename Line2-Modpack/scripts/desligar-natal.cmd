@echo off
rem Atalho que evita bloqueio de politica de scripts do PowerShell.
rem Uso: desligar-natal.cmd            (desliga neve/Natal)
rem      desligar-natal.cmd -Religar   (volta ao normal)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0desligar-natal.ps1" %*
pause
