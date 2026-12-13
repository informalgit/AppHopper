@echo off
setlocal
cd /d "%~dp0"
if errorlevel 1 (
  echo [FAIL] Could not enter native directory.
  exit /b 1
)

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
  echo [FAIL] No C++20 compiler found.
  exit /b 1
)

set "BUILD=%TEMP%\AppHopper-native-selftest-%RANDOM%-%RANDOM%.exe"
"%CXX%" -std=c++20 -O2 -Wall -Wextra -Wno-missing-field-initializers -Wno-cast-function-type -mconsole -municode -static -static-libgcc -static-libstdc++ src\main.cpp -o "%BUILD%" -ldwmapi -lwinhttp -lole32 -loleaut32 -luuid -lshcore -lwtsapi32 -lbcrypt -lversion -ladvapi32 -lshell32 -lgdi32 -luser32 -lwindowscodecs -ltaskschd
if errorlevel 1 (
  del /q "%BUILD%" >nul 2>&1
  exit /b %ERRORLEVEL%
)

"%BUILD%" --self-test
set "RESULT=%ERRORLEVEL%"
if not "%RESULT%"=="0" goto cleanup

if "%~1"=="" goto cleanup
for %%A in (%*) do call :run_optional "%%~A"
goto cleanup

:cleanup
del /q "%BUILD%" >nul 2>&1
exit /b %RESULT%

:run_optional
if /i "%~1"=="--hook-health" (
  "%BUILD%" --hook-health-test
  if errorlevel 1 set "RESULT=1"
)
if /i "%~1"=="--startup-bench" (
  "%BUILD%" --startup-bench
  if errorlevel 1 set "RESULT=1"
)
if /i "%~1"=="--idle-bench" (
  "%BUILD%" --idle-bench 60
  if errorlevel 1 set "RESULT=1"
)
exit /b 0
