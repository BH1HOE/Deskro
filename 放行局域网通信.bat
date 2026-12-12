@echo off
chcp 936 >nul
setlocal
cd /d "%~dp0"

net session >nul 2>&1
if errorlevel 1 (
  echo 需要管理员权限，正在申请提权...
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)

set "EXE=%~dp0桌小强.exe"
if not exist "%EXE%" (
  echo [错误] 没有在当前文件夹找到 桌小强.exe
  echo 请把本文件放到 桌小强.exe 所在文件夹后再运行。
  pause
  exit /b 1
)

echo 正在为下面这个程序放行局域网通信：
echo   %EXE%
echo.

netsh advfirewall firewall delete rule name="桌小强 局域网发现 (UDP 47821)" >nul 2>&1
netsh advfirewall firewall delete rule name="桌小强 局域网互传 (TCP 47822)" >nul 2>&1
netsh advfirewall firewall delete rule name="桌小强 语音通话 (UDP 47823)" >nul 2>&1
netsh advfirewall firewall delete rule name="桌小强 视频通话 (UDP 47824)" >nul 2>&1
netsh advfirewall firewall delete rule name="桌小强 远程控制 (UDP 47825)" >nul 2>&1
netsh advfirewall firewall add rule name="桌小强 局域网发现 (UDP 47821)" dir=in action=allow protocol=UDP localport=47821 program="%EXE%" profile=any enable=yes >nul
netsh advfirewall firewall add rule name="桌小强 局域网互传 (TCP 47822)" dir=in action=allow protocol=TCP localport=47822 program="%EXE%" profile=any enable=yes >nul
netsh advfirewall firewall add rule name="桌小强 语音通话 (UDP 47823)" dir=in action=allow protocol=UDP localport=47823 program="%EXE%" profile=any enable=yes >nul
netsh advfirewall firewall add rule name="桌小强 视频通话 (UDP 47824)" dir=in action=allow protocol=UDP localport=47824 program="%EXE%" profile=any enable=yes >nul
netsh advfirewall firewall add rule name="桌小强 远程控制 (UDP 47825)" dir=in action=allow protocol=UDP localport=47825 program="%EXE%" profile=any enable=yes >nul

echo 已完成，下面两条规则应显示为“已启用”：
netsh advfirewall firewall show rule name="桌小强 局域网发现 (UDP 47821)" | findstr /C:"规则名称" /C:"已启用"
netsh advfirewall firewall show rule name="桌小强 局域网互传 (TCP 47822)" | findstr /C:"规则名称" /C:"已启用"
netsh advfirewall firewall show rule name="桌小强 语音通话 (UDP 47823)" | findstr /C:"规则名称" /C:"已启用"
netsh advfirewall firewall show rule name="桌小强 视频通话 (UDP 47824)" | findstr /C:"规则名称" /C:"已启用"
netsh advfirewall firewall show rule name="桌小强 远程控制 (UDP 47825)" | findstr /C:"规则名称" /C:"已启用"
echo.
echo 如果仍互相看不到，请确认两台电脑连在同一个路由器、同一网段，
echo 且路由器没有开启「AP 隔离」或「访客网络」。
pause
