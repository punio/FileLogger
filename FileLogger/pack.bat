@echo off
dotnet pack "%~dp0FileLogger.nuspec" --output "%~dp0nuget"
exit /b %errorlevel%
