@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem NewDesk Windows build - no nested CMD or START invocation.
rem All output is written to build.log, then shown before PAUSE.
pushd "%~dp0"
if errorlevel 1 (
    echo ERROR: Cannot open the project folder.
    pause
    exit /b 1
)
set "BUILDLOG=%CD%\build.log"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
call :do_build > "%BUILDLOG%" 2>&1
set "RC=%ERRORLEVEL%"
echo.
echo ===== NewDesk build.log =====
type "%BUILDLOG%"
echo.
if "%RC%"=="0" (
    echo SUCCESS: NewDesk.exe was built.
) else (
    echo FAILED: exit code %RC%. Check build.log in the same folder.
)
echo.
echo Press any key to close this window.
pause >nul
popd
exit /b %RC%

:do_build
echo NewDesk v1.4.3 - build
echo Date: %DATE% %TIME%
echo Folder: %CD%
echo Compiler: %CSC%
if not exist "%CSC%" (
    echo ERROR: .NET Framework C# compiler csc.exe was not found.
    exit /b 2
)
echo Compiling src\*.cs ...
if exist "NewDesk.next.exe" del /q "NewDesk.next.exe" >nul 2>&1
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /out:NewDesk.next.exe /win32icon:res\app.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll src\*.cs
if errorlevel 1 (
    echo ERROR: Compiler returned a failure; old NewDesk.exe remains unchanged.
    exit /b 3
)
if not exist "NewDesk.next.exe" (
    echo ERROR: Compiler did not create NewDesk.next.exe.
    exit /b 4
)
if exist "NewDesk.exe" (
    copy /y "NewDesk.exe" "NewDesk.previous.exe" >nul
    if errorlevel 1 (
        echo ERROR: Could not back up the previous NewDesk.exe.
        exit /b 5
    )
)
move /y "NewDesk.next.exe" "NewDesk.exe" >nul
if errorlevel 1 (
    echo ERROR: Could not replace NewDesk.exe. Close any running NewDesk process first.
    exit /b 6
)
echo SUCCESS: NewDesk.exe v1.4.3 created.
exit /b 0
