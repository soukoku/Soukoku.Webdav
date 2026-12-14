@echo off
cls
dotnet clean src\Soukoku.Webdav -c Release
dotnet pack src\Soukoku.Webdav -c Release -o build
pause