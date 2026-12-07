@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

echo ============================================
echo   双机直播助手 - 编译脚本
echo ============================================
echo.

set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [错误] 找不到 .NET Framework 编译器：
    echo        %CSC%
    echo        请确认系统已安装 .NET Framework 4.x
    pause
    exit /b 1
)

if not exist "src\ProgramGui.cs" (
    echo [错误] 找不到 src\ProgramGui.cs
    pause
    exit /b 1
)

rem 程序正在运行时无法覆盖 exe，先提示
if exist "双机直播助手.exe" (
    tasklist /fi "imagename eq 双机直播助手.exe" 2>nul | find /i "双机直播助手.exe" >nul
    if not errorlevel 1 (
        echo [错误] 双机直播助手.exe 正在运行，请先完全退出再编译
        pause
        exit /b 1
    )
)

set ICON_OPT=
if exist "src\app.ico" (
    set ICON_OPT=/win32icon:src\app.ico
    echo [图标] 使用 src\app.ico
) else (
    echo [图标] 未找到 src\app.ico，将编译为无自定义图标的版本
)

echo [编译] 正在编译...
echo.

"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 ^
  /win32manifest:src\app.manifest ^
  %ICON_OPT% ^
  /out:双机直播助手.exe ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll ^
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ^
  src\*.cs

if errorlevel 1 (
    echo.
    echo [失败] 编译出错，请查看上方错误信息
    pause
    exit /b 1
)

echo.
echo [完成] 已生成 双机直播助手.exe
for %%F in ("双机直播助手.exe") do echo        大小: %%~zF 字节
echo.
pause
