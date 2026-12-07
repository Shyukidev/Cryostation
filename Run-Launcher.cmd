@echo off
rem Restores, checks, builds and starts Cryostation for manual testing.
rem Double-click this file, or run "Run-Launcher.cmd --help" for options.
rem Environment changes made here stay in this script's process.
setlocal EnableExtensions DisableDelayedExpansion

rem Capture the script folder before SHIFT changes %0.
set "SCRIPT_DIR=%~dp0"
set "CONFIGURATION=Debug"
set "NO_BUILD="
set "NO_PAUSE="
set "USE_FIXTURES="
set "SHOW_HELP="
set "BAD_OPTION="
set "PUSHED="
set "EXIT_CODE=0"
set "APP_PROJECT=src\Launcher.App\Launcher.App.csproj"
set "POWERSHELL_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"

:parse_args
if "%~1"=="" goto :args_done
if /i "%~1"=="--release" (set "CONFIGURATION=Release" & goto :next_arg)
if /i "%~1"=="--no-build" (set "NO_BUILD=1" & goto :next_arg)
if /i "%~1"=="--no-pause" (set "NO_PAUSE=1" & goto :next_arg)
if /i "%~1"=="--fixtures" (set "USE_FIXTURES=1" & goto :next_arg)
if /i "%~1"=="--help" (set "SHOW_HELP=1" & goto :next_arg)
if /i "%~1"=="-h" (set "SHOW_HELP=1" & goto :next_arg)
if "%~1"=="/?" (set "SHOW_HELP=1" & goto :next_arg)
if not defined BAD_OPTION set "BAD_OPTION=%~1"
:next_arg
shift
goto :parse_args

:args_done
if defined SHOW_HELP goto :help
if defined BAD_OPTION goto :bad_option

pushd "%SCRIPT_DIR%"
if errorlevel 1 goto :no_repo
set "PUSHED=1"
set "REPO_DIR=%CD%"
if "%REPO_DIR:~-1%"=="\" set "REPO_DIR=%REPO_DIR:~0,-1%"

set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "AVALONIA_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=1"

echo Cryostation - %CONFIGURATION% development run
echo Launcher data and logs: "%LOCALAPPDATA%\UniversalModLauncher"
set "FIXTURE_DIR=%REPO_DIR%\catalog\fixtures\development"
if defined USE_FIXTURES goto :check_fixtures
echo Catalog: the published production catalog, read over the network from
echo shyukidev.github.io when it is first needed, for example when Browse Mods
echo opens. Only a current signed catalog allows installing mods. Use --fixtures
echo for the offline development test catalog.
goto :fixtures_checked
:check_fixtures
if not exist "%FIXTURE_DIR%\catalog.json" goto :no_fixtures
echo Catalog: local development test fixtures. Downloads are verified and kept in the
echo launcher's development data folder; nothing is installed. A development preview
echo also lists two sample mods as installed, so update states can be reviewed.
:fixtures_checked
echo.

where dotnet >nul 2>nul
if errorlevel 1 goto :no_dotnet
if defined NO_BUILD goto :skip_build
if not exist "%POWERSHELL_EXE%" goto :no_powershell

rem A launcher started from this configuration's output folder locks the files that the build replaces.
set "APP_BIN_DIR=%REPO_DIR%\src\Launcher.App\bin\%CONFIGURATION%\"
"%POWERSHELL_EXE%" -NoProfile -NonInteractive -Command "if (Get-Process -Name 'Launcher.App' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($env:APP_BIN_DIR, [StringComparison]::OrdinalIgnoreCase) }) { exit 10 }; exit 0"
if "%ERRORLEVEL%"=="10" goto :already_running

echo Restoring packages in locked mode...
dotnet restore "%APP_PROJECT%" --locked-mode
set "EXIT_CODE=%ERRORLEVEL%"
if not "%EXIT_CODE%"=="0" goto :restore_failed

echo.
echo Checking that Avalonia build telemetry imports are excluded...
"%POWERSHELL_EXE%" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "tools\Assert-NoBuildTelemetry.ps1"
set "EXIT_CODE=%ERRORLEVEL%"
if not "%EXIT_CODE%"=="0" goto :telemetry_check_failed

echo.
echo Building the %CONFIGURATION% configuration...
dotnet build "%APP_PROJECT%" --configuration %CONFIGURATION% --no-restore
set "EXIT_CODE=%ERRORLEVEL%"
if not "%EXIT_CODE%"=="0" goto :build_failed
goto :start_app

:skip_build
echo Skipping restore, the telemetry check and the build because --no-build was given.

:start_app
echo.
echo Starting Cryostation. Close the launcher window to finish.
if defined USE_FIXTURES goto :start_with_fixtures
dotnet run --project "%APP_PROJECT%" --configuration %CONFIGURATION% --no-build
set "EXIT_CODE=%ERRORLEVEL%"
goto :app_closed

:start_with_fixtures
dotnet run --project "%APP_PROJECT%" --configuration %CONFIGURATION% --no-build -- --dev-fixture-catalog "%FIXTURE_DIR%" --dev-installed-state "%FIXTURE_DIR%\installed-state.json"
set "EXIT_CODE=%ERRORLEVEL%"

:app_closed
if not "%EXIT_CODE%"=="0" goto :run_failed
echo Cryostation closed.
goto :end

:help
call :usage
goto :end

:bad_option
echo Unknown option: "%BAD_OPTION%"
echo.
call :usage
set "EXIT_CODE=2"
goto :end

:no_repo
echo Could not open the folder that contains this script: "%SCRIPT_DIR%"
set "EXIT_CODE=1"
goto :end

:no_fixtures
echo The development fixture catalog was not found: "%FIXTURE_DIR%\catalog.json"
echo Start without --fixtures, or restore the catalog\fixtures folder from the repository.
set "EXIT_CODE=1"
goto :end

:no_dotnet
echo The dotnet command was not found on PATH.
echo Install the .NET SDK version selected by global.json (see README.md), then try again.
set "EXIT_CODE=1"
goto :end

:no_powershell
echo Windows PowerShell was not found at "%POWERSHELL_EXE%".
echo It is needed for the running-launcher and build-telemetry checks.
set "EXIT_CODE=1"
goto :end

:already_running
echo Cryostation (%CONFIGURATION% build) is already running from this folder.
echo Close the launcher window first; a running launcher locks the files that the build replaces.
set "EXIT_CODE=1"
goto :end

:restore_failed
echo.
echo Package restore failed with exit code %EXIT_CODE%. See the output above.
echo Locked mode needs the checked-in packages.lock.json files, and the first restore needs access to NuGet.org.
goto :end

:telemetry_check_failed
echo.
echo The Avalonia build-telemetry check failed with exit code %EXIT_CODE%, so the launcher was not built.
goto :end

:build_failed
echo.
echo The build failed with exit code %EXIT_CODE%. See the output above.
goto :end

:run_failed
echo.
echo Cryostation exited with code %EXIT_CODE%.
if defined NO_BUILD echo If no %CONFIGURATION% build exists yet, run Run-Launcher.cmd without --no-build.
echo Launcher logs: "%LOCALAPPDATA%\UniversalModLauncher\logs"
goto :end

:usage
echo Usage: Run-Launcher.cmd [--release] [--no-build] [--fixtures] [--no-pause] [--help]
echo.
echo Restores packages in locked mode, checks that Avalonia build telemetry is
echo excluded, builds Cryostation and starts it for manual testing.
echo.
echo   --release    Build and start the Release configuration. Default: Debug.
echo   --no-build   Skip restore, the telemetry check and the build, and start
echo                the most recent build of the selected configuration.
echo   --fixtures   Start with the local development test catalog in
echo                catalog\fixtures\development. Some entries fail on purpose.
echo                Downloads are verified and kept under the launcher data
echo                folder in "development"; nothing is installed. Two sample
echo                mods are shown as installed (a labelled preview, read from
echo                installed-state.json) so that update states can be reviewed.
echo   --no-pause   Do not wait for a key press after an error.
echo   --help, -h   Show this help.
echo.
echo Without --fixtures, Cryostation uses the published production catalog and
echo requests it and its signature over the network from shyukidev.github.io.
echo.
echo Telemetry opt-outs apply only to this script and the commands it starts.
exit /b 0

:end
if defined PUSHED popd
if not "%EXIT_CODE%"=="0" if not defined NO_PAUSE (
    echo.
    pause
)
endlocal & exit /b %EXIT_CODE%
