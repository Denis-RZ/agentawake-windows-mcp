"""Drives a probe app through the AgentAwake MCP server and checks what the app itself reports.

    python tests/run.py path\\to\\AgentAwake.exe [--dotnet dotnet.exe] [--framework net10.0-windows]

The probe runs as .NET Framework and as modern .NET, because the two expose different UI Automation
providers. Everything happens on a hidden desktop. Build output goes to a temporary folder.
"""
import argparse
import json
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

PROBE = Path(__file__).resolve().parent / "probe"
CSC = Path(r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe")


class Server:
    def __init__(self, executable):
        self.process = subprocess.Popen([executable, "--desktop-mcp", "claude"], stdin=subprocess.PIPE,
                                        stdout=subprocess.PIPE)
        self.lines = queue.Queue()
        self.count = 0
        threading.Thread(target=lambda: [self.lines.put(line) for line in self.process.stdout], daemon=True).start()

    def call(self, tool, **arguments):
        """Returns the tool result, or the error text. Raises queue.Empty if the server hangs."""
        self.count += 1
        request = {"jsonrpc": "2.0", "id": self.count, "method": "tools/call",
                   "params": {"name": tool, "arguments": arguments}}
        self.process.stdin.write(json.dumps(request).encode() + b"\n")
        self.process.stdin.flush()
        while (response := json.loads(self.lines.get(timeout=30)))["id"] != self.count:
            pass  # A late answer to a call that already timed out.
        result = response["result"]
        text = result["content"][0]["text"]
        return text if result.get("isError") else json.loads(text)

    def window(self, title, seconds=10):
        wait = self.call("desktop_wait", conditions=[{"kind": "window_open", "title": title}],
                         timeoutMs=seconds * 1000)
        return wait["conditions"][0]["window"]["id"] if wait["status"] == "matched" else None

    def control(self, window, name, *types):
        page = self.call("desktop_inspect", window=window)
        if isinstance(page, str):
            raise AssertionError(page)
        return next(item for item in page["elements"]
                    if item["name"] == name and (not types or item["type"] in types))

    def act(self, window, name, action, *types, **extra):
        element = self.control(window, name, *types)["element"]
        return self.call("desktop_act", window=window, element=element, action=action, **extra)

    def close(self):
        self.process.stdin.close()
        try:
            self.process.wait(5)
        except subprocess.TimeoutExpired:
            self.process.kill()


def check_probe(agentawake, probe, modern_link):
    server, failures = Server(agentawake), 0

    def check(label, run, expected):
        nonlocal failures
        started = time.time()
        try:
            actual = run()
        except (AssertionError, StopIteration, queue.Empty) as error:
            actual = repr(error)
        passed = expected in actual if isinstance(actual, str) and isinstance(expected, str) else actual == expected
        failures += not passed
        print(f"  {'ok  ' if passed else 'FAIL'} {label} ({time.time() - started:.1f}s)"
              + ("" if passed else f": expected {expected!r}, got {actual!r}"))

    def after(expected, run):
        reply = run()
        if isinstance(reply, str):
            return reply
        wait = server.call("desktop_wait", timeoutMs=3000, conditions=[
            {"kind": "control", "window": window, "name": "Result", "value": expected}])
        return expected if wait["status"] == "matched" else str(wait["conditions"][0]["observedValues"])

    def click(name, *types):
        bounds = server.control(window, name, *types)["bounds"]
        return server.call("desktop_click", window=window, x=bounds["x"] + 10, y=bounds["y"] + bounds["height"] // 2)

    def result():
        return server.control(window, "Result", "Edit")["value"]

    def in_child_window(opener, name):
        """Uses a control listed under the main window that is really in a window above it."""
        server.act(window, opener, "invoke")
        time.sleep(1)
        item = server.control(window, name)
        if item["bounds"] is not None or not item["window"]:
            return f"bounds do not match the main window's screenshot: {item}"
        return after(name, lambda: server.act(window, name, "invoke"))

    def press_arrow():
        page = server.call("desktop_inspect", window=window)["elements"]
        start = next(i for i, item in enumerate(page) if item["type"] == "Spinner")
        arrow = next(item for item in page[start:] if item["type"] == "Button")
        return after("Number 1", lambda: server.call("desktop_act", window=window, element=arrow["element"], action="invoke"))

    def select_marked():
        before = result()
        reply = server.act(window, "mark 2", "select")
        time.sleep(0.5)
        return "unchanged" if result() == before else f"{result()} {reply}"

    def modal(button, title):
        server.act(window, button, "invoke")
        child = server.window(title, 4)
        blocked = server.act(window, "Save", "invoke")
        if "dialog blocks" not in blocked:
            return f"the blocked window accepted a click: {blocked}"
        return after(title + " closed", lambda: server.act(child, "OK", "invoke"))

    try:
        server.call("desktop_launch", executable=str(probe))
        window = server.window("Probe")
        check("set text", lambda: server.act(window, "Input", "set_value", text="Проверка 42"), {"sent": True})
        for name, action, expected in [
            ("Save", "invoke", "Saved 1 Проверка 42"), ("Check", "toggle", "Check True"),
            ("Second", "select", "Second True"), ("two", "select", "List two"), ("node 2", "select", "Tree node 2"),
            ("Tool", "invoke", "Tool"), ("Refresh", "invoke", "Refresh"),
        ]:
            check(f"{action} {name}", lambda: after(expected, lambda: server.act(window, name, action)), expected)
        server.act(window, "Combo", "expand", "ComboBox")
        check("select in drop-down", lambda: after("Combo green", lambda: server.act(window, "green", "select")), "Combo green")
        check("click link by bounds", lambda: after("Link", lambda: click("Link", "Hyperlink", "Text", "Pane")), "Link")
        check("menu item over a button", lambda: in_child_window("File", "Open"), "Open")
        check("child window over a button", lambda: in_child_window("Palette", "Pen"), "Pen")
        check("partly hidden link", lambda: after("Clipped link", lambda: server.act(window, "Clipped link", "invoke")
                                                   if modern_link is None else click("Clipped link", *modern_link)), "Clipped link")
        check("partly hidden row", lambda: after("Rows row 1", lambda: server.act(window, "row 1", "select")), "Rows row 1")
        check("row out of view", lambda: after("Rows row 30", lambda: server.act(window, "row 30", "select")), "Rows row 30")
        check("selecting does not check", select_marked, "unchanged")
        check("number box arrow", press_arrow, "Number 1")
        check("disabled button", lambda: server.act(window, "Disabled", "invoke"), "disabled")
        check("dialog from button", lambda: modal("Modal", "Button dialog"), "Button dialog closed")
        check("dialog from toolbar", lambda: modal("Tool modal", "Tool dialog"), "Tool dialog closed")
        check("button after dialogs", lambda: after("Saved 2 Проверка 42", lambda: server.act(window, "Save", "invoke")),
              "Saved 2 Проверка 42")
        server.act(window, "Hang", "invoke")
        check("app that hangs", lambda: server.call("desktop_inspect", window=window), "not responding")
        check("reset after hang", lambda: server.call("desktop_reset"), {"reset": True})
    finally:
        server.close()
    return failures


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser()
    parser.add_argument("agentawake")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--framework", default="net10.0-windows")
    options = parser.parse_args()
    failures = 0
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder:
        classic = Path(folder) / "classic" / "Probe.exe"
        modern = Path(folder) / "modern"
        classic.parent.mkdir()
        subprocess.run([CSC, "-nologo", "-target:winexe", f"-out:{classic}", PROBE / "Probe.cs"], check=True)
        source = shutil.copytree(PROBE, Path(folder) / "source")
        build = subprocess.run([options.dotnet, "build", source / "Probe.csproj", "-v", "q", "-nologo", "-o", modern,
                                f"-p:ProbeFramework={options.framework}"], capture_output=True)
        if build.returncode:
            sys.exit(build.stdout.decode(errors="replace"))
        for label, probe, modern_link in ((".NET Framework", classic, None),
                                           (options.framework, modern / "Probe.exe", ("Text", "Pane", "Hyperlink"))):
            print(label)
            failures += check_probe(options.agentawake, probe, modern_link)
            time.sleep(1)
    print("All checks passed." if not failures else f"{failures} checks failed.")
    return failures != 0


if __name__ == "__main__":
    sys.exit(main())
