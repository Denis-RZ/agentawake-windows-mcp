---
name: agentawake-desktop
description: Test a local Windows GUI app on a hidden desktop with AgentAwake when the user asks for background testing, parallel GUI work, or to keep their own screen and input free.
---

# Test Windows apps in the background

Use the local MCP server `agentawake-desktop`. The client may display its tools as `mcp__agentawake_desktop__desktop_*`.

1. Build or locate the intended test `.exe`. Call `desktop_launch` with its absolute path and an optional array of command-line arguments.
2. Call `desktop_windows` to get an owned window ID. A dialog can have an empty title and an `ownerId` that links it to its owner. Call `desktop_inspect` for control IDs and follow `nextOffset` as needed. Use `desktop_act` with IDs from the current page to invoke, toggle, or set a value. For lists, use `select` on an item with `canSelect`. Use `expand` on a collapsed drop-down if its items are missing, then re-inspect. After every action, start inspection from the first page and verify the result. For lists, check `isSelected`, `selectedItems`, or `value` if available. A control with a `window` field is in an open menu or child window: `desktop_act` works on it, but inspect that window to use coordinates. If `desktop_act` returns `completed: false`, the app was still busy. Check `desktop_windows` and the result before you repeat the action. If a dialog blocks the window, close the dialog first.
3. Use `desktop_screenshot` for a PNG of that window. Use its window-relative coordinates, or the center of `bounds` from `desktop_inspect`, with `desktop_click`, `desktop_drag`, or `desktop_scroll`. Use `desktop_key` for a single navigation key. These actions post window messages. Inspect again or capture the result to confirm the app acted on them.
4. When an action takes time, call `desktop_wait` with `conditions` and an optional `timeoutMs` (default 5000). Wait for an exact title with `{"kind":"window_open","title":"Settings"}`, a previously seen window to disappear with `{"kind":"window_closed","window":"1028A"}`, or a named control in a known window with `{"kind":"control","window":"703BC","name":"Save status","value":"Saved"}`. Omit `value` to check visibility by name alone. Use the actual window IDs and names from this connection. All conditions must match. A `timed_out` result includes the last observation for each condition. Inspect before acting on a control.
5. Call `desktop_reset` when finished with the workspace, unless the user asked to leave its apps running.

Each MCP connection has its own hidden Windows desktop. Use window IDs returned by that connection. Some WPF windows produce a blank PNG client area; use accessibility state to verify those tests. Windows Forms tabs on modern .NET can be reported shifted by one, so check which page opened. The workspace runs under the Windows user account, so use trusted executables.

If the server is unavailable, report that before doing any foreground GUI work when the user asked to keep their desktop free.
