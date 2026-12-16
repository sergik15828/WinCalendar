@echo off
if exist "%APPDATA%\Microsoft\Windows\Start Menu\Programs\WinCalendar\WinCalendar Settings.lnk" (
  start "" "%APPDATA%\Microsoft\Windows\Start Menu\Programs\WinCalendar\WinCalendar Settings.lnk"
) else (
  echo Run Start.cmd first.
  pause
)
