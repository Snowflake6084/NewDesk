@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem NewDesk build + self-test, Windows CMD native CRLF format.
rem Never START another console; always PAUSE with the full build result.
pushd "%~dp0"
if errorlevel 1 (
    echo ERROR: Cannot open the project folder.
    pause
    exit /b 1
)
set "BUILDLOG=%CD%\build.log"
set "TESTLOG=%CD%\selftest.log"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
> "%TESTLOG%" echo NOT RUN
call :do_build_and_test > "%BUILDLOG%" 2>&1
set "RC=%ERRORLEVEL%"
echo.
echo ===== NewDesk build.log =====
type "%BUILDLOG%"
echo.
echo ===== NewDesk selftest.log =====
if exist "%TESTLOG%" type "%TESTLOG%"
echo.
if "%RC%"=="0" (
    echo SUCCESS: self-test passed and NewDesk.exe was built.
) else (
    echo FAILED: exit code %RC%. Old NewDesk.exe has not been replaced.
)
echo Logs: build.log and selftest.log in this folder.
echo Press any key to close this window.
pause >nul
popd
exit /b %RC%

:do_build_and_test
echo NewDesk v1.4.3 - build and test
echo Date: %DATE% %TIME%
echo Folder: %CD%
echo Compiler: %CSC%
if not exist "%CSC%" (
    echo ERROR: .NET Framework C# compiler csc.exe was not found.
    exit /b 2
)
echo [1/3] Compiling self-tests ...
if exist "NewDeskSelfTest.exe" del /q "NewDeskSelfTest.exe" >nul 2>&1
"%CSC%" /nologo /target:exe /optimize+ /codepage:65001 /out:NewDeskSelfTest.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll src\*.cs
if errorlevel 1 (
    echo ERROR: Self-test compilation failed; release build was not started.
    exit /b 3
)
if not exist "NewDeskSelfTest.exe" (
    echo ERROR: Compiler did not create NewDeskSelfTest.exe.
    exit /b 4
)
echo [2/3] Running self-tests ...
"%CD%\NewDeskSelfTest.exe" --selftest > "%TESTLOG%" 2>&1
if errorlevel 1 (
    echo ERROR: Self-tests failed. See selftest.log.
    exit /b 5
)
echo [3/3] Compiling release exe ...
if exist "NewDesk.next.exe" del /q "NewDesk.next.exe" >nul 2>&1
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /out:NewDesk.next.exe /win32icon:res\app.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll src\*.cs
if errorlevel 1 (
    echo ERROR: Release compilation failed; old NewDesk.exe remains unchanged.
    exit /b 6
)
if not exist "NewDesk.next.exe" (
    echo ERROR: Compiler did not create NewDesk.next.exe.
    exit /b 7
)
if exist "NewDesk.exe" (
    copy /y "NewDesk.exe" "NewDesk.previous.exe" >nul
    if errorlevel 1 (
        echo ERROR: Could not back up the previous NewDesk.exe.
        exit /b 8
    )
)
move /y "NewDesk.next.exe" "NewDesk.exe" >nul
if errorlevel 1 (
    echo ERROR: Could not replace NewDesk.exe. Close any running NewDesk process first.
    exit /b 9
)
if exist "NewDeskSelfTest.exe" del /q "NewDeskSelfTest.exe" >nul 2>&1
echo SUCCESS: NewDesk.exe v1.4.3 created after passing self-tests.
exit /b 0
