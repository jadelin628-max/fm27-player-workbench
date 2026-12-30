@echo off
chcp 65001 >nul
title FM27 球员工作台
cd /d "%~dp0"

where python >nul 2>nul
if errorlevel 1 (
  echo 未找到 Python。请安装 Python 3.11+，或直接运行 FM27球员工作台.exe。
  pause
  exit /b 1
)

python -c "import fmsave, zstandard" >nul 2>nul
if errorlevel 1 (
  echo 首次运行：正在安装依赖 ...
  python -m pip install -r requirements.txt
)

python server.py
if errorlevel 1 (
  echo.
  echo 启动失败，请查看上方错误信息。
  pause
)
