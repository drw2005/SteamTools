@echo off
setlocal
title 删除 GitHubAccel 本地根证书
rem ============================================================
rem  删除 GitHubAccel 安装的本地根证书（GitHubAccel Local CA）。
rem  以后不再使用 GitHubAccel 时，手动运行本文件清理即可。
rem  建议先退出 GitHubAccel 并关闭浏览器，再右键本文件「以管理员身份运行」。
rem ============================================================

set TP=6D45AC729E5BD9DD9DA80833B33855AEB66B7473

net session >nul 2>&1
if errorlevel 1 (
    echo 请右键本文件，选择「以管理员身份运行」。
    echo.
    pause
    exit /b 1
)

echo 正在删除 GitHubAccel Local CA 根证书...
echo.

set FOUND=0
reg query "HKCU\Software\Microsoft\SystemCertificates\Root\Certificates\%TP%" >nul 2>&1
if not errorlevel 1 (
    reg delete "HKCU\Software\Microsoft\SystemCertificates\Root\Certificates\%TP%" /f >nul 2>&1
    echo   [当前用户] 已从「受信任的根证书颁发机构」删除
    set FOUND=1
)
reg query "HKLM\Software\Microsoft\SystemCertificates\Root\Certificates\%TP%" >nul 2>&1
if not errorlevel 1 (
    reg delete "HKLM\Software\Microsoft\SystemCertificates\Root\Certificates\%TP%" /f >nul 2>&1
    echo   [本地计算机] 已从「受信任的根证书颁发机构」删除
    set FOUND=1
)

if exist "%~dp0GitHubAccel-LocalCA.cer" del /f /q "%~dp0GitHubAccel-LocalCA.cer" >nul 2>&1

set LEFT=0
reg query "HKCU\Software\Microsoft\SystemCertificates\Root\Certificates\%TP%" >nul 2>&1
if not errorlevel 1 set LEFT=1
reg query "HKLM\Software\Microsoft\SystemCertificates\Root\Certificates\%TP%" >nul 2>&1
if not errorlevel 1 set LEFT=1

echo.
if "%LEFT%"=="1" (
    echo 删除未完成：请确认已「以管理员身份运行」。也可以在 certmgr.msc 中手动删除「GitHubAccel Local CA」。
) else (
    if "%FOUND%"=="1" (
        echo 完成：GitHubAccel Local CA 根证书已删除，浏览器重新打开后即不再信任。
    ) else (
        echo 没有找到 GitHubAccel Local CA 根证书（可能已经删除过了）。
    )
)
echo.
pause
endlocal
