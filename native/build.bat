@echo off
setlocal
cd /d "%~dp0"
if errorlevel 1 (
  echo [FAIL] Could not enter native build directory.
  exit /b 1
)

call :resolve_toolchain
if errorlevel 1 exit /b 1

set "TARGET=%~dp0AppHopper.exe"
set "BUILD=%~dp0AppHopper.build-%RANDOM%-%RANDOM%.exe"
set "RES=%TEMP%\AppHopper-native-%RANDOM%-%RANDOM%.o"

"%WINDRES%" -DAPPHOPPER_EMBED_MANIFEST app.rc -O coff -o "%RES%"
if errorlevel 1 (
  echo [FAIL] windres failed.
  del /q "%RES%" >nul 2>&1
  exit /b 1
)

"%CXX%" -std=c++20 -O2 -s -Wall -Wextra -Wno-missing-field-initializers -Wno-cast-function-type -mwindows -municode -static -static-libgcc -static-libstdc++ src\main.cpp "%RES%" -o "%BUILD%" -ldwmapi -lwinhttp -lole32 -loleaut32 -luuid -lshcore -lwtsapi32 -lbcrypt -lversion -ladvapi32 -lshell32 -lgdi32 -luser32 -lwindowscodecs -ltaskschd
set "RC=%ERRORLEVEL%"
del /q "%RES%" >nul 2>&1
if not "%RC%"=="0" (
  echo [FAIL] C++20 build failed with errorlevel %RC%.
  del /q "%BUILD%" >nul 2>&1
  exit /b %RC%
)

if exist "%TARGET%" (
  move /y "%TARGET%" "%TARGET%.prev" >nul 2>&1
)
move /y "%BUILD%" "%TARGET%" >nul
if errorlevel 1 (
  echo [FAIL] Could not promote "%BUILD%" to "%TARGET%".
  if exist "%TARGET%.prev" move /y "%TARGET%.prev" "%TARGET%" >nul 2>&1
  del /q "%BUILD%" >nul 2>&1
  exit /b 1
)
if exist "%TARGET%.prev" del /q "%TARGET%.prev" >nul 2>&1

echo [OK] Built "%TARGET%".
exit /b 0

:resolve_toolchain
if defined APPHOPPER_CXX (
  set "CXX=%APPHOPPER_CXX%"
) else if not defined CXX (
  for /f "delims=" %%P in ('where g++ 2^>nul') do if not defined CXX set "CXX=%%P"
)
if not defined CXX if exist "C:\Strawberry\c\bin\g++.exe" set "CXX=C:\Strawberry\c\bin\g++.exe"
if not defined CXX if exist "C:\msys64\ucrt64\bin\g++.exe" set "CXX=C:\msys64\ucrt64\bin\g++.exe"
if not defined CXX if exist "C:\msys64\mingw64\bin\g++.exe" set "CXX=C:\msys64\mingw64\bin\g++.exe"
if not defined CXX (
  for /f "delims=" %%P in ('where clang++ 2^>nul') do if not defined CXX set "CXX=%%P"
)
if not defined CXX (
  echo [FAIL] No C++20 compiler found. Set APPHOPPER_CXX or add g++/clang++ to PATH.
  exit /b 1
)

if defined APPHOPPER_WINDRES (
  set "WINDRES=%APPHOPPER_WINDRES%"
) else if not defined WINDRES (
  for %%D in ("%CXX%") do if exist "%%~dpDwindres.exe" set "WINDRES=%%~dpDwindres.exe"
)
if not defined WINDRES (
  for /f "delims=" %%P in ('where windres 2^>nul') do if not defined WINDRES set "WINDRES=%%P"
)
if not defined WINDRES (
  for /f "delims=" %%P in ('where llvm-windres 2^>nul') do if not defined WINDRES set "WINDRES=%%P"
)
if not defined WINDRES (
  echo [FAIL] No windres/llvm-windres found.
  exit /b 1
)
exit /b 0
