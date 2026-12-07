@echo off
rem AgentAwake low-battery hook. Claude Code and Codex run it after every tool call.
rem While the battery is low, the tray writes battery-notice.json next to this script,
rem and its text reaches the agent as additional context asking it to stop.
rem The hook stays quiet otherwise and never blocks the tool call.
rem Codex runs it only after the user trusts it in /hooks; the first run leaves a mark
rem so the tray can stop reminding the user to review it.
if "%~1"=="codex" if not exist "%~dp0battery-hook-codex.ok" type nul > "%~dp0battery-hook-codex.ok" 2>nul
if exist "%~dp0battery-notice.json" type "%~dp0battery-notice.json"
exit /b 0
