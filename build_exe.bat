@echo off
chcp 65001 >nul
title 重新打包 FM27 球员工作台
cd /d "%~dp0"
echo 正在检查 PyInstaller ...
python -m pip install --quiet pyinstaller
python -m PyInstaller --noconfirm --clean --onefile --windowed ^
  --name "FM27球员工作台" ^
  --icon "%~dp0assets\icon.ico" ^
  --version-file "%~dp0assets\version.txt" ^
  --add-data "%~dp0web;web" ^
  --collect-all fmsave ^
  --collect-all backports.zstd ^
  --hidden-import backports.zstd ^
  --collect-all zstandard ^
  --hidden-import zstandard ^
  --exclude-module numpy --exclude-module pandas --exclude-module polars ^
  --exclude-module PIL --exclude-module tkinter --exclude-module matplotlib ^
  --exclude-module scipy --exclude-module unittest ^
  --distpath "%~dp0build_out\dist" --workpath "%~dp0build_out\work" --specpath "%~dp0build_out" ^
  server.py
if errorlevel 1 (
  echo 打包失败，请查看上方错误。
  pause
  exit /b 1
)
copy /Y "%~dp0build_out\dist\FM27球员工作台.exe" "%~dp0FM27球员工作台.exe" >nul
rmdir /S /Q "%~dp0build_out\work" 2>nul
rmdir /S /Q "%~dp0build_out" 2>nul
echo 打包完成：FM27球员工作台.exe
pause
