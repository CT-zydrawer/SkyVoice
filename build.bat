@echo off
chcp 65001 >nul
rem ============================================
rem SkyVoice publisher: single-file self-contained exe
rem Output: dist\SkyVoice.exe (no .NET runtime needed)
rem ============================================
set "PATH=C:\Program Files\dotnet;%PATH%"
cd /d "%~dp0"

echo ====== SkyVoice 发布（Release 单文件） ======
dotnet publish SkyVoice.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true ^
  -o dist

if %errorlevel% neq 0 (
  echo.
  echo [失败] 发布出错，请查看上方日志。
  pause
  exit /b 1
)

echo.
echo [成功] 单文件版本已生成：dist\SkyVoice.exe
echo        双击即可运行，不依赖任何 .NET 环境。
pause
