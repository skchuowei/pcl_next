@echo off
chcp 65001 >nul
setlocal
set "EXE=%~dp0NextLink.exe"
if not exist "%EXE%" set "EXE=%APPDATA%\PCL\NextLink\NextLink.exe"
if not exist "%EXE%" (
  echo 未找到 NextLink.exe。请把 NextLink.exe 放到本扩展的 tools 目录，或放到 %APPDATA%\PCL\NextLink\。
  pause
  exit /b 1
)
set "CODE="
set /p "CODE=请输入邀请码（Next 大厅短码，形如 XXXXX-XXXXX-xxxxxxxx）: "
if "%CODE%"=="" (
  echo 已取消。
  pause
  exit /b 1
)
"%EXE%" join "%CODE%"
echo.
pause