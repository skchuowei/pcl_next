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
set "PORT="
set /p "PORT=房主 MC 端口（直接回车 = 25565）: "
if "%PORT%"=="" set "PORT=25565"
"%EXE%" create --port %PORT%
echo.
pause