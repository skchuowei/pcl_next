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
"%EXE%" modes
echo.
set "ID="
set /p "ID=要设为默认的联机方式 id（next / ce / terracotta，直接回车不改）: "
if not "%ID%"=="" "%EXE%" config --mode %ID%
echo.
pause