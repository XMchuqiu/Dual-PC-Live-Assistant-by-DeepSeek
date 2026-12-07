@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

rem ============================================================
rem  双机直播助手 - 打包脚本（生成可在任意 Win10/11 x64 上直接运行的压缩包）
rem
rem  用法：
rem    pack.bat            打包 v1.1.1
rem    pack.bat v1.2.0     指定版本号
rem
rem  产物：
rem    dist\双机直播助手.exe                         单文件主程序
rem    dist\双机直播助手_<版本>_portable.zip         绿色包（含 ffmpeg，解压即用）
rem ============================================================

set VER=%~1
if "%VER%"=="" set VER=v1.1.1

set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [错误] 找不到 .NET Framework 编译器：%CSC%
    echo        请确认系统已安装 .NET Framework 4.x
    pause
    exit /b 1
)

echo [1/4] 编译...
if not exist dist mkdir dist
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 ^
  /win32manifest:src\app.manifest /win32icon:src\app.ico ^
  /out:dist\双机直播助手.exe ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll ^
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ^
  src\*.cs
if errorlevel 1 (
    echo [失败] 编译出错
    pause
    exit /b 1
)

set PKG=dist\_pkg\双机直播助手
echo [2/4] 组装目录：%PKG%
if exist dist\_pkg rmdir /s /q dist\_pkg
mkdir "%PKG%"
mkdir "%PKG%\bin"

copy /y "dist\双机直播助手.exe" "%PKG%\" >nul
copy /y "LICENSE" "%PKG%\" >nul
copy /y "README.md" "%PKG%\" >nul
if exist "docs\使用说明.txt" copy /y "docs\使用说明.txt" "%PKG%\说明.txt" >nul
if exist "docs" xcopy /e /i /y /q "docs" "%PKG%\docs" >nul

if exist "bin\ffmpeg.exe" (
    copy /y "bin\ffmpeg.exe" "%PKG%\bin\" >nul
    echo       [ffmpeg] 已打入包内，目标机无需联网下载
) else (
    echo       [ffmpeg] 未找到 bin\ffmpeg.exe，包内不含 ffmpeg（首次运行会提示下载）
)

echo [3/4] 压缩...
if exist "dist\双机直播助手_%VER%_portable.zip" del /q "dist\双机直播助手_%VER%_portable.zip"
tar -a -c -f "dist\双机直播助手_%VER%_portable.zip" -C "dist\_pkg" "双机直播助手"
if errorlevel 1 (
    echo [失败] 压缩失败
    pause
    exit /b 1
)
rmdir /s /q "dist\_pkg"

echo [4/4] 完成
for %%F in ("dist\双机直播助手.exe") do echo       exe : %%F  %%~zF 字节
for %%F in ("dist\双机直播助手_%VER%_portable.zip") do echo       zip : %%F  %%~zF 字节
echo.
echo 提示：绿色包解压到任意目录即可运行；程序名、目录名不要改（配置与相对路径依赖它）。
pause
