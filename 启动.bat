@echo off
echo ====================================================
echo 桌面整理工具 - 一键启动 (最新发布版)
echo ====================================================

cd /d "%~dp0"

if exist publish\DesktopOrganizer.exe (
    echo.
    echo 启动发布版 (publish)
    start "" "publish\DesktopOrganizer.exe"
) else (
    echo 发布版不存在，正在构建...
    dotnet build src\DesktopOrganizer\DesktopOrganizer.csproj -c Release --no-dependencies --verbosity quiet
    if %errorlevel%==0 (
        echo 构建完成，启动...
        start "" "publish\DesktopOrganizer.exe"
    ) else (
        echo 构建失败！请检查 .NET SDK
        pause
    )
)

echo.
echo 面板已启动（若在任务栏看到绿色图标，说明用了旧缓存）
echo 请按 Ctrl+C 结束面板
echo.

