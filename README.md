# AgentAwake — Background GUI Testing and Teamwork for Codex and Claude Code on Windows

AgentAwake is a small tray app for people who work with **Codex** or **Claude Code** on Windows 11. It does three things:

- **Tests your app without taking your screen.** The agent opens a Windows app on a hidden desktop, clicks, types, and checks the result. You keep your own mouse and keyboard. This part is a local **MCP server for background GUI testing** and works on Windows 11 Home, without RDP.
- **Lets one agent check the other.** Claude does a task and Codex reviews it, or the other way round. You get the result when both are done. [See how it works](#let-codex-and-claude-code-check-each-other)
- **Keeps the computer awake while agents work.** On a laptop with a low battery, it asks them to stop and then puts Windows to sleep or hibernates it.

**[Download AgentAwake for Windows 11 x64](https://github.com/Denis-RZ/agentawake-windows-mcp/releases/latest)** · [MCP setup for Codex and Claude Code](#run-desktop-ui-tests-in-the-background)

![While you write a team update, Codex saves an order on a hidden desktop, restarts the app, and verifies the customer name and notes](docs/screenshots/background-gui-test.gif)

*Both windows were captured in separate AgentAwake sessions. Scripted typing on the left represents your work. On the right, Codex checks that the demo app saved both fields by reopening it and reading them back.*

## Install on Windows 11

1. Download `AgentAwake-Setup-…-x64.exe` from [GitHub Releases](https://github.com/Denis-RZ/agentawake-windows-mcp/releases/latest). The installer includes the .NET Desktop runtime and installs for the current Windows user.
2. Select **Claude Code**, **Codex**, or both. Choose whether AgentAwake should start when you sign in to Windows.
3. For Codex, open `/hooks` in a local Codex CLI and review the AgentAwake commands if prompted. Start a new agent session to load the hooks. [Codex hooks documentation](https://learn.chatgpt.com/docs/hooks)
4. Look for AgentAwake near the Windows clock. If Windows hides the icon, open the **^** tray overflow menu.

AgentAwake and its installer follow the Windows display language. English, Russian, Simplified Chinese, and Traditional Chinese are supported, with English as the fallback.

Upgrading keeps open agent sessions working: setup restarts the tray, and the desktop MCP servers that are already running keep serving their sessions from the previous version until those sessions end. New sessions use the new version. Keep **Claude Code** selected in setup to add the subagent hooks.

## Let Codex and Claude Code check each other

An agent that checks its own work can miss its own mistakes. With both Codex and Claude Code installed, you can have one do the work and the other review it:

1. Double-click the AgentAwake tray icon, choose a Git project, and describe the task in your own words.
2. The first agent makes the change, runs the tests, and writes a short report.
3. The second agent looks at the code and is asked to run the tests itself. If it finds a problem, the first one gets it back to fix, up to two times.
4. Windows tells you when the work is accepted or when it needs your decision.

![Teamwork window: Claude fixes a cart total, Codex finds a problem with an empty cart, Claude fixes it, and Codex accepts the result](docs/screenshots/teamwork-accepted.png)

*An example task. Codex noticed that an empty cart had stopped working, so Claude had to fix it before the result was accepted.*

If the agents cannot decide something, they ask you. Pick an answer, type your own, or ask the other agent for advice first.

![A question from Codex with two options, a field for your own answer, and a button to ask Claude](docs/screenshots/teamwork-question.png)

You can also start this from a chat: ask Codex or Claude Code to hand a task over, and the result comes back to the same chat. Nothing uses tokens while it waits. The [teamwork guide](docs/TEAM.md) has the commands and the limits.

You can write the task in any language, and the agents report in the same one.

**Before you try it:** use it only with projects you trust, and commit your work first, because there is no automatic undo. The agents do not stop to ask for permission. Claude Code can run any `python`, `node`, or `dotnet` command under your Windows account, outside a sandbox. Each task uses the limits of your Codex and Claude subscriptions.

## Run desktop UI tests in the background

| MCP setting | Value |
| --- | --- |
| Server name | `agentawake-desktop` |
| Transport | Local `stdio` |
| Launch | `AgentAwake.exe --desktop-mcp codex` or `AgentAwake.exe --desktop-mcp claude` |
| Main tools | `desktop_launch`, `desktop_windows`, `desktop_inspect`, `desktop_screenshot`, `desktop_act`, `desktop_type`, `desktop_key`, `desktop_wait`, `desktop_reset` |
| Agent instructions | [AgentAwake desktop skill](skills/agentawake-desktop/SKILL.md) |

Register the server with the client you use. The path below is the default installer location.

```powershell
$exe = "$env:LOCALAPPDATA\Programs\AgentAwake\AgentAwake.exe"
codex mcp add agentawake-desktop -- $exe --desktop-mcp codex
claude mcp add --scope user agentawake-desktop -- $exe --desktop-mcp claude
```

### Make the testing skill available in future sessions

Copy the [AgentAwake desktop skill](skills/agentawake-desktop/SKILL.md) into your agent's personal skills directory. From a clone or extracted copy of this repository, run the lines for the client you use. The example uses the default profile paths.

~~~powershell
# Codex
$codexSkillDir = New-Item -ItemType Directory -Force "$env:USERPROFILE\.codex\skills\agentawake-desktop"
Copy-Item .\skills\agentawake-desktop\SKILL.md $codexSkillDir.FullName

# Claude Code
$claudeSkillDir = New-Item -ItemType Directory -Force "$env:USERPROFILE\.claude\skills\agentawake-desktop"
Copy-Item .\skills\agentawake-desktop\SKILL.md $claudeSkillDir.FullName
~~~

### Run a smoke test

Open a fresh agent session and try a prompt like this.

> Use AgentAwake to test saving settings in C:\path\to\MyApp.exe on a hidden desktop.

For the underlying workflow, use `desktop_launch` with the absolute path to your test `.exe`, then `desktop_windows`, `desktop_inspect`, and `desktop_act`. It can take a PNG of a selected test window with `desktop_screenshot`. Use `desktop_click` for a coordinate click in that PNG and check the resulting screen or controls. Ask it to call `desktop_reset` after the test to stop its apps. Closing the MCP connection also stops the processes it launched.

`desktop_windows` includes untitled windows. Use `ownerId` to identify a dialog attached to another window. To change a list selection, inspect the list or expand the drop-down with `desktop_act`, re-inspect, and call `select` on an item with `canSelect`. After the action, use `isSelected` on the item or `selectedItems` / `value` on the list to verify the result when the app exposes those properties.

`desktop_inspect` also reports whether a control is `enabled` and the `bounds` of its visible part in the window's screenshot. The center of `bounds` works with `desktop_click`. A control in an open menu or a child window is listed under its owner with a `window` ID instead of `bounds`. `desktop_act` works on it directly. To click it by coordinates, inspect or capture that window.

`desktop_act` returns `completed: false` when the app is still busy with the action after 10 seconds. Check the windows and the result before repeating it. Input to a window that is blocked by a dialog, or to an app that does not respond, returns an error.

Use screenshot-relative coordinates for `desktop_drag` and `desktop_scroll`. A drag follows a straight line from the starting control. For vertical scrolling, positive `notches` scroll up and negative `notches` scroll down. These tools send window messages inside the workspace. Some controls rely on system input state and may ignore them. Verify the result with a fresh inspection or screenshot.

Use `desktop_type` to type text, and `desktop_key` to press a key with optional modifiers, such as `Enter`, `F5`, `Ctrl+S`, or `Alt+F4`. Both go to the control that has the keyboard focus. Pass `element` from the latest inspection to focus a control first. Typing replaces selected text, so press `Ctrl+A` first to replace everything. Keyboard input works in the tested Windows Forms, WPF, Win32, and Microsoft Edge windows.

Check the text after typing, because some controls change or drop it:

- If the app is too slow or opens a dialog, part of the text may already be typed. The result has `completed: false` and the number of characters in `typed`, or an error says how many were typed. Continue with the rest instead of repeating the whole text.
- A text box can limit the length of its text.
- Press `F2` before typing in a Windows Forms `DataGridView` cell. Without it the grid drops the text.
- A letter key follows the keyboard layout of the app. To choose an item in an open menu by its letter, use `desktop_type`.

Hidden desktops share the clipboard with your desktop. `desktop_key` refuses copy, cut, and paste keys unless the agent passes `useClipboard: true`, which the tool description allows only after you agree. The server cannot recognize a Copy button or menu item, or a web page that copies text by itself, so these can still replace your clipboard.

Use `desktop_wait` after an action whose result may take time. It checks all supplied conditions and returns `matched` or `timed_out` with the last observation for each condition. It can wait for an exact window title (`window_open`), for a window ID to disappear from the visible workspace (`window_closed`), or for a named UI Automation control to be visible with an optional exact `value`. Use window IDs from this MCP connection and the exact control names returned by `desktop_inspect`.

For example, after invoking Save, wait for the dialog to disappear and the status control in its parent window to read Saved. Replace the example window IDs and text with the actual values.

```json
{
  "timeoutMs": 5000,
  "conditions": [
    { "kind": "window_closed", "window": "1028A" },
    { "kind": "control", "window": "703BC", "name": "Save status", "value": "Saved" }
  ]
}
```

For large windows, pass the `nextOffset` from `desktop_inspect` as `offset` to read the next page. Control IDs apply to the current page. Inspect again from the first page after an action.

Each connection owns a Win32 desktop and a Windows job object for its app processes. Actions and captures require a window owned by that connection. The workspace runs under your Windows account, so its app processes have normal access to your files. It provides desktop separation for trusted local applications. Apps that require elevated privileges, physical keyboard or mouse input, or reuse an existing process on another desktop need a different test environment.

Window capture depends on the application renderer. The tested WinForms window returned its full contents. In the tested WPF window, accessibility controls worked and the PNG contained a blank client area. Use control inspection to check the outcome in that case.

Windows Forms on modern .NET can report tab names and positions shifted by one when it has a tab control. After selecting a tab, check the page that opened.

## Test AgentAwake itself

`tests/run.py` starts a small Windows Forms app on a hidden desktop, as .NET Framework and as modern .NET, and compares what each action did in the app with what the server reported. It needs Python 3 and a .NET SDK.

```
python tests/run.py C:\path\to\AgentAwake.exe
```

## AgentAwake, Windows-MCP, and Anode

| Tool | Where it runs | When it fits |
| --- | --- | --- |
| **AgentAwake for Windows** | Separate hidden Win32 desktop per MCP connection. Tested on Windows 11 Home x64. No RDP setup. | Smoke-test a local executable while you keep using your desktop. |
| [Windows-MCP](https://github.com/CursorTouch/Windows-MCP) | Controls the Windows desktop it runs on and uses a control gate for direct input and user takeover. | Automate the current desktop with a broader set of keyboard, mouse, and window tools. |
| [Anode](https://github.com/skulitom/Anode) | Uses a separate Windows child session via loopback Remote Desktop. Its setup requires an edition with an RDP host, so Windows Home is unsupported. | Run background workflows that need a full interactive Windows session. |

The comparison follows the projects' documented setup and input behavior. AgentAwake's hidden desktops share your Windows account and files.

## Agent activity and sleep prevention

AgentAwake can also keep Windows awake during tracked coding tasks, including Claude Code subagents. Task-start notifications name the agent, and the tray shows active agents and open hidden desktops. When Claude reports a running monitor, background work, or a scheduled check in its hooks, AgentAwake shows that state and holds a system power request between turns. During this wait the display follows the Windows power plan. Windows can sleep according to that plan after the pending work clears and the 15-minute task cooldown has elapsed.

![AgentAwake 1.6.0 tray menu showing Monitoring and Check scheduled](docs/screenshots/tray-claude-monitoring.png)

*AgentAwake 1.6.0 showing a sample Claude monitor and a scheduled check.*

| Icon | Meaning |
| --- | --- |
| Green | At least one tracked agent is working |
| Amber | Claude has pending work or the cooldown is in progress |
| Gray | Windows can sleep according to its power plan |
| Red | Windows reported a power request error |

Right-click the tray icon to change sign-in startup, keep the display on, allow sleep immediately, change the low-battery stop, or exit. To change the default 15-minute delay, edit `graceSeconds` in the installation directory's `settings.json` and restart AgentAwake.

## Stop agents on a low battery

On a laptop, AgentAwake can stop working agents before the battery runs out and then put Windows to sleep or hibernate it. When the battery is not charging, reaches the chosen level, and at least one agent is working, AgentAwake shows a warning with a countdown. It asks every working Claude Code and Codex agent to stop. Each agent receives the request after its next tool call, writes down where it stopped, tells you why, and ends its turn. When all agents have stopped, AgentAwake waits another 30 seconds and then suspends the computer. If an agent is still working when the wait ends, AgentAwake suspends the computer anyway.

![AgentAwake low-battery warning with a countdown, Hibernate now, and Cancel](docs/screenshots/low-battery-warning.png)

Connecting the charger cancels the stop. **Cancel** in the warning also cancels it, and the stop does not start again until the battery charges above the chosen level. **Hibernate now** or **Sleep now** suspends the computer at once.

Open **Low battery…** in the tray menu to choose:

| Setting | Default |
| --- | --- |
| On/off | On |
| Battery level | 15% (5–50%) |
| Maximum wait for the agents | 5 minutes (1–60) |
| Then | Hibernate, or Sleep if hibernation is unavailable |

![AgentAwake low-battery settings: battery level, maximum wait, hibernate or sleep, and Test without sleep](docs/screenshots/low-battery-settings.png)

On Modern Standby laptops, sleep still drains the battery, so hibernation is the safer choice at a low level. **Test without sleep** runs the whole sequence, including asking the agents to stop, without suspending the computer.

The request reaches the agents through a `PostToolUse` hook, `BatteryHook.cmd`. Setup installs it only on computers with a battery. The hook prints `battery-notice.json` while a stop is in progress and prints nothing otherwise, so it never blocks a tool call. Claude Code picks up the hook in sessions that are already open.

Codex runs a new or changed hook only after you trust it: type `/hooks` in Codex, trust the AgentAwake command, and start a new Codex chat. Until Codex has run the hook, the tray menu shows **Codex: trust the battery hook in /hooks…**, which copies `/hooks` to the clipboard and explains the steps, and AgentAwake reminds you once after a Codex turn. **Installation status** shows whether the Codex battery hook works.

## Common questions

### Do I need both Claude Code and Codex?

One is enough for desktop testing and for keeping Windows awake. For example, if you use Claude Code on Windows, select only **Claude Code** during setup. Teamwork needs both.

### Will AgentAwake keep my monitor on?

By default, the display follows your Windows power plan. Choose **Keep the display on** in the tray menu to keep the display on during tracked work and the cooldown. AgentAwake remembers this setting after a restart. Windows limits system power requests on battery in Modern Standby. Closing the lid or manually selecting Sleep can still suspend the PC. [Microsoft power request documentation](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-powersetrequest)

### How can I check the installation?

Open **Installation status** in the tray menu. It shows the tray version, the versions of running Codex and Claude MCP servers in your Windows session, and the hook events missing from the local configuration. **Last hook events** shows whether AgentAwake has received events since it started.

### What does AgentAwake log?

The app receives lifecycle events through a local, same-user named pipe. The tray's **Last hook events** menu shows the most recent event received from each agent since AgentAwake started. The `activity.log` file records event names, active session counts, and notification activity. The `hook-errors.log` file records delivery failures reported by the hook. Prompt excerpts can appear in the tray and start notifications. Both log files omit prompt text and assistant replies.

Teamwork is different. It keeps your task, the reports, and copies of the project files in `%LOCALAPPDATA%\AgentAwake\Team` on your computer. They stay there until you delete them.

### How do I uninstall it?

If you registered the desktop server, run `codex mcp remove agentawake-desktop` or `claude mcp remove --scope user agentawake-desktop` in the clients you configured. Open **Settings → Apps → Installed apps** in Windows and uninstall AgentAwake. If you copied the skill into a personal skills directory, delete that AgentAwake skill folder as well. The uninstaller removes its hook entries and startup entry while preserving other agent settings, along with the local AgentAwake settings and activity log. Teamwork files stay in `%LOCALAPPDATA%\AgentAwake\Team`. Delete that folder if you no longer need them.

## Build from source

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Inno Setup 6](https://jrsoftware.org/isinfo.php). Run the build script in PowerShell.

```powershell
.\installer\Build-Installer.ps1 -ISCC 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
```

The build writes the Windows installer to `artifacts/`. AgentAwake is licensed under [MIT](LICENSE).
