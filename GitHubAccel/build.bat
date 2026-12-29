@echo off
rem 需要系统自带的 .NET Framework 4.x csc（Windows 7 及以上自带）
setlocal
set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo 未找到 csc.exe，请确认系统为 64 位且已安装 .NET Framework 4.x
  exit /b 1
)
set /p VER=<VERSION
if "%VER%"=="" set VER=1.0
(
echo namespace GitHubAccel
echo {
echo     static class AppInfo
echo     {
echo         public const string Version = "%VER%";
echo     }
echo }
) > "src\Version.g.cs"
if not exist dist mkdir dist
"%CSC%" -nologo -codepage:65001 -target:winexe -platform:x64 -optimize+ ^
  "-out:dist\GitHubAccel.exe" "-win32manifest:src\app.manifest" ^
  -r:System.dll -r:System.Core.dll -r:System.Drawing.dll -r:System.Windows.Forms.dll ^
  "src\Program.cs" "src\HostsManager.cs" "src\GitHubProxy.cs" "src\SniParser.cs" "src\DohResolver.cs" "src\NetworkTest.cs" "src\MitmTunnel.cs" "src\CertManager.cs" "src\LocalCerts.g.cs" "src\Version.g.cs"
if errorlevel 1 exit /b 1
echo 编译完成：dist\GitHubAccel.exe (v%VER%)
