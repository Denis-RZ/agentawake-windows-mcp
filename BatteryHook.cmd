@echo off
rem AgentAwake low-battery hook. Claude Code and Codex run it after every tool call.
rem While the battery is low, the tray writes battery-notice.json next to this script,
rem and its text reaches the agent as additional context asking it to stop.
rem The hook stays quiet otherwise and never blocks the tool call.
if exist "%~dp0battery-notice.json" type "%~dp0battery-notice.json"
exit /b 0
