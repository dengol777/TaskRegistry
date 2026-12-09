
@echo off
chcp 65001 >nul
title ЗАДАЧИ — Менеджер задач службы охраны труда

set "PATH=%USERPROFILE%\.dotnet;%PATH%"
cd /d "%~dp0"

echo ==========================================
echo       ЗАДАЧИ — Менеджер задач службы ОТ
echo ==========================================
echo.
echo Запуск приложения...
echo.

dotnet run --urls http://localhost:5088

echo.
echo Приложение остановлено.
pause
