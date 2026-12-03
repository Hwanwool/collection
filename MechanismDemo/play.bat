@echo off
chcp 65001 >nul
title MechanismDemo 离线演示
cd /d "%~dp0"

echo.
echo  =============================================
echo     MechanismDemo 离线演示包
echo     正在启动本地服务器，请稍候...
echo     启动后浏览器会自动打开页面
echo     关闭本窗口即可退出
echo  =============================================
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-server.ps1"

if errorlevel 1 (
    echo.
    echo  启动失败：请确认 start-server.ps1 与网页文件位于同一目录。
    echo.
    pause
)
