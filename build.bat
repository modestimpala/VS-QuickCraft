@echo off
cd /d "%~dp0"
dotnet run --project CakeBuild\CakeBuild.csproj -- %*
exit /b %ERRORLEVEL%
