using System.IO;
using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Runtime.InteropServices;

internal static class DesktopMcp
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly Tool[] Tools =
    [
        new("desktop_launch", "Launch a local Windows application on this hidden workspace. Requires an absolute path to an existing .exe.", """
            {"type":"object","properties":{"executable":{"type":"string"},"args":{"type":"array","items":{"type":"string"}}},"required":["executable"],"additionalProperties":false}
            """),
        new("desktop_windows", "List visible windows in this workspace, including untitled dialogs. ownerId links a dialog to its visible owner in the workspace.", """
            {"type":"object","properties":{},"additionalProperties":false}
            """),
        new("desktop_inspect", "Read a page of accessible controls in one owned window. bounds is relative to the screenshot, so its center works with desktop_click. A control with its own window field is in a menu or child window: inspect that window to click it by coordinates. Pass nextOffset to continue until it is null. Use element IDs from the current page only. Start again without an offset after an action.", """
            {"type":"object","properties":{"window":{"type":"string"},"offset":{"type":"integer","minimum":0}},"required":["window"],"additionalProperties":false}
            """),
        new("desktop_act", "Act on a control from the latest desktop_inspect result. Select an item with canSelect, or expand/collapse a control with expandState. completed: false means the app is still busy with the action, for example because it opened a dialog. Check the result before repeating it. Inspect again to verify the outcome.", """
            {"type":"object","properties":{"window":{"type":"string"},"element":{"type":"integer","minimum":0},"action":{"enum":["invoke","toggle","set_value","select","expand","collapse"]},"text":{"type":"string"}},"required":["window","element","action"],"additionalProperties":false}
            """),
        new("desktop_screenshot", "Capture one owned window as PNG. If the app returns a blank client area, use desktop_inspect to verify its state.", """
            {"type":"object","properties":{"window":{"type":"string"}},"required":["window"],"additionalProperties":false}
            """),
        new("desktop_click", "Post a left click to coordinates in a PNG of an owned window. x and y are relative to the screenshot. Inspect again to verify the result.", """
            {"type":"object","properties":{"window":{"type":"string"},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0}},"required":["window","x","y"],"additionalProperties":false}
            """),
        new("desktop_drag", "Post a left-button drag from one screenshot-relative point to another in the same owned window. Inspect or capture the result afterwards.", """
            {"type":"object","properties":{"window":{"type":"string"},"fromX":{"type":"integer","minimum":0},"fromY":{"type":"integer","minimum":0},"toX":{"type":"integer","minimum":0},"toY":{"type":"integer","minimum":0}},"required":["window","fromX","fromY","toX","toY"],"additionalProperties":false}
            """),
        new("desktop_scroll", "Post vertical mouse wheel input to a point relative to the screenshot. Positive notches scroll up, negative notches scroll down. Verify the resulting scroll position.", """
            {"type":"object","properties":{"window":{"type":"string"},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0},"notches":{"type":"integer","minimum":-10,"maximum":10,"not":{"const":0}}},"required":["window","x","y","notches"],"additionalProperties":false}
            """),
        new("desktop_type", "Type text at the caret of a control, like a person at the keyboard. It replaces selected text, so press Ctrl+A first to replace everything. Pass element from the latest desktop_inspect to focus that control first. Otherwise the text goes to the focused control. A line break presses Enter. Press F2 first in a data grid cell. If the app is slow or opens a dialog, the result says how many characters were typed: type only the rest. Verify the value with desktop_inspect.", """
            {"type":"object","properties":{"window":{"type":"string"},"text":{"type":"string","minLength":1,"maxLength":5000},"element":{"type":"integer","minimum":0}},"required":["window","text"],"additionalProperties":false}
            """),
        new("desktop_key", "Press one key, with optional modifiers, in the focused control of an owned window: Enter, F5, Ctrl+S, Ctrl+Shift+Left, Alt+F4. Keys: letters, digits, F1-F24, Tab, Enter, Escape, Space, Backspace, Delete, Insert, Home, End, PageUp, PageDown, Left, Up, Right, Down, Plus, Minus, Comma, Period. To enter text, use desktop_type: a letter key alone follows the keyboard layout. Pass element from the latest desktop_inspect to focus that control first. Copy, cut and paste share the clipboard with the user's desktop and need useClipboard: true, only after the user agrees. The same applies to Copy, Cut and Paste buttons and menu items. Verify the result with inspection or a screenshot.", """
            {"type":"object","properties":{"window":{"type":"string"},"key":{"type":"string"},"element":{"type":"integer","minimum":0},"useClipboard":{"type":"boolean","default":false}},"required":["window","key"],"additionalProperties":false}
            """),
        new("desktop_wait", "After an action, wait until all conditions match in this workspace. Use window_open with an exact title, window_closed with a previously seen window ID, or control with a window ID and an exact UI Automation name, plus an optional expected value. Read matched or timed_out and the last observation for each condition.", """
            {
              "type":"object",
              "properties":{
                "conditions":{
                  "type":"array","minItems":1,"maxItems":8,
                  "items":{
                    "type":"object",
                    "properties":{
                      "kind":{"enum":["window_open","window_closed","control"]},
                      "title":{"type":"string","description":"Exact title, for window_open only."},
                      "window":{"type":"string","description":"ID from desktop_windows or a successful window_open wait, required for window_closed and control."},
                      "name":{"type":"string","minLength":1,"description":"Exact accessible name from desktop_inspect, required for control."},
                      "value":{"type":"string","description":"Optional exact UI Automation value, for control only."}
                    },"required":["kind"],"additionalProperties":false
                  }
                },
                "timeoutMs":{"type":"integer","minimum":1,"maximum":20000,"default":5000}
              },"required":["conditions"],"additionalProperties":false
            }
            """),
        new("desktop_reset", "Stop the applications launched in this workspace. Other workspaces and the user's desktop are unaffected.", """
            {"type":"object","properties":{},"additionalProperties":false}
            """)
    ];

    public static int Run(string agent)
    {
        int exitCode = 1;
        var worker = new Thread(() => exitCode = Serve(agent));
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();
        return exitCode;
    }

    private static int Serve(string agent)
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            HiddenWorkspace? workspace = null;
            try
            {
                while (input.ReadLine() is { } line)
                {
                    try
                    {
                        using var request = JsonDocument.Parse(line);
                        var message = request.RootElement;
                        if (message.ValueKind != JsonValueKind.Object)
                        {
                            WriteError(output, null, -32600, "Invalid request");
                            continue;
                        }
                        if (!message.TryGetProperty("id", out var id))
                            continue;
                        if (!message.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
                        {
                            WriteError(output, id, -32600, "Invalid request");
                            continue;
                        }
                        message.TryGetProperty("params", out var parameters);
                        switch (method.GetString())
                        {
                            case "initialize":
                                var requested = parameters.ValueKind == JsonValueKind.Object
                                    && parameters.TryGetProperty("protocolVersion", out var version)
                                    && version.ValueKind == JsonValueKind.String ? version.GetString() : null;
                                WriteResult(output, id, new
                                {
                                    protocolVersion = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25"
                                        ? requested : "2025-11-25",
                                    capabilities = new { tools = new { } },
                                    serverInfo = new { name = "agentawake-desktop", version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) }
                                });
                                break;
                            case "ping":
                                WriteResult(output, id, new { });
                                break;
                            case "tools/list":
                                WriteResult(output, id, new
                                {
                                    tools = Tools.Select(tool => new { tool.Name, tool.Description, inputSchema = Schema(tool.Schema) })
                                });
                                break;
                            case "tools/call":
                                try
                                {
                                    string name = ReadString(parameters, "name");
                                    parameters.TryGetProperty("arguments", out var arguments);
                                    workspace ??= new HiddenWorkspace(agent);
                                    WriteResult(output, id, Call(workspace, name, arguments));
                                }
                                catch (Exception error)
                                {
                                    WriteResult(output, id, new { isError = true, content = new[] { Text(error.Message) } });
                                }
                                break;
                            default:
                                WriteError(output, id, -32601, "Method not found");
                                break;
                        }
                    }
                    catch (JsonException)
                    {
                        WriteError(output, null, -32700, "Parse error");
                    }
                }
            }
            finally
            {
                workspace?.Dispose();
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            using var diagnostics = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false));
            diagnostics.WriteLine(error.Message);
            return 1;
        }
    }

    private static object Call(HiddenWorkspace workspace, string name, JsonElement arguments)
    {
        switch (name)
        {
            case "desktop_launch":
                string executable = ReadString(arguments, "executable");
                string[] args = arguments.TryGetProperty("args", out var argsValue)
                    ? argsValue.EnumerateArray().Select(arg => arg.GetString() ?? throw new ArgumentException("Expected string arguments.")).ToArray()
                    : [];
                return Describe(new { processId = workspace.Launch(executable, args) });
            case "desktop_windows":
                return Describe(new { windows = workspace.Windows() });
            case "desktop_inspect":
                return Describe(workspace.Inspect(ReadString(arguments, "window"),
                    arguments.TryGetProperty("offset", out var offset) ? offset.GetInt32() : 0));
            case "desktop_act":
                string? text = arguments.TryGetProperty("text", out var value) ? value.GetString() : null;
                return DescribeAction(workspace.Act(ReadString(arguments, "window"), arguments.GetProperty("element").GetInt32(),
                    ReadString(arguments, "action"), text));
            case "desktop_screenshot":
                byte[] image = workspace.Screenshot(ReadString(arguments, "window"));
                return new { content = new[] { new { type = "image", data = Convert.ToBase64String(image), mimeType = "image/png" } } };
            case "desktop_click":
                workspace.Click(ReadString(arguments, "window"), arguments.GetProperty("x").GetInt32(),
                    arguments.GetProperty("y").GetInt32());
                return Describe(new { sent = true });
            case "desktop_drag":
                workspace.Drag(ReadString(arguments, "window"), arguments.GetProperty("fromX").GetInt32(),
                    arguments.GetProperty("fromY").GetInt32(), arguments.GetProperty("toX").GetInt32(),
                    arguments.GetProperty("toY").GetInt32());
                return Describe(new { sent = true });
            case "desktop_scroll":
                workspace.Scroll(ReadString(arguments, "window"), arguments.GetProperty("x").GetInt32(),
                    arguments.GetProperty("y").GetInt32(), arguments.GetProperty("notches").GetInt32());
                return Describe(new { sent = true });
            case "desktop_key":
                return DescribeAction(workspace.PressKey(ReadString(arguments, "window"), OptionalElement(arguments),
                    ReadString(arguments, "key"),
                    arguments.TryGetProperty("useClipboard", out var useClipboard) && useClipboard.GetBoolean()));
            case "desktop_type":
                string typing = ReadString(arguments, "text").Replace("\r\n", "\n");
                int typed = workspace.TypeText(ReadString(arguments, "window"), OptionalElement(arguments), typing);
                return typed == typing.Length ? Describe(new { sent = true }) : Describe(new
                {
                    sent = true,
                    completed = false,
                    typed,
                    hint = $"The app handled {typed} of {typing.Length} characters in time. It may have opened a dialog: call desktop_windows. Check the text, then type only the rest."
                });
            case "desktop_wait":
                if (arguments.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("desktop_wait requires an arguments object.");
                return Describe(Wait(workspace, arguments));
            case "desktop_reset":
                workspace.Reset();
                return Describe(new { reset = true });
            default:
                throw new ArgumentException("Unknown desktop tool.");
        }
    }

    private static HiddenWorkspace.WaitResult Wait(HiddenWorkspace workspace, JsonElement arguments)
    {
        if (arguments.EnumerateObject().Any(property => property.Name is not ("conditions" or "timeoutMs")))
            throw new ArgumentException("Use conditions and optional timeoutMs with desktop_wait.");

        int timeout = 5000;
        if (arguments.TryGetProperty("timeoutMs", out var timeoutValue)
            && (timeoutValue.ValueKind != JsonValueKind.Number || !timeoutValue.TryGetInt32(out timeout)
                || timeout is < 1 or > 20000))
            throw new ArgumentException("timeoutMs must be an integer between 1 and 20000.");

        var conditions = arguments.GetProperty("conditions");
        if (conditions.ValueKind != JsonValueKind.Array || conditions.GetArrayLength() is < 1 or > 8)
            throw new ArgumentException("Provide between 1 and 8 wait conditions.");

        var requested = conditions.EnumerateArray().Select(condition =>
        {
            if (condition.ValueKind != JsonValueKind.Object
                || condition.EnumerateObject().Any(property => property.Name is not ("kind" or "title" or "window" or "name" or "value")))
                throw new ArgumentException("Each wait condition must use the fields documented by desktop_wait.");

            string kind = ReadString(condition, "kind");
            string? title = OptionalString(condition, "title");
            string? window = OptionalString(condition, "window");
            string? name = OptionalString(condition, "name");
            string? value = OptionalString(condition, "value");
            return kind switch
            {
                "window_open" when title is not null && window is null && name is null && value is null
                    => new HiddenWorkspace.WaitCondition(kind, Title: title),
                "window_closed" when !string.IsNullOrEmpty(window) && title is null && name is null && value is null
                    => new HiddenWorkspace.WaitCondition(kind, Window: window),
                "control" when !string.IsNullOrEmpty(window) && !string.IsNullOrEmpty(name) && title is null
                    => new HiddenWorkspace.WaitCondition(kind, Window: window, Name: name, Value: value),
                _ => throw new ArgumentException("Use window_open with title, window_closed with window, or control with window, name, and optional value.")
            };
        }).ToArray();

        return workspace.Wait(requested, TimeSpan.FromMilliseconds(timeout));
    }

    private static int? OptionalElement(JsonElement arguments) =>
        arguments.TryGetProperty("element", out var element) ? element.GetInt32() : null;

    private static object DescribeAction(bool completed) => Describe(completed ? new { sent = true } : new
    {
        sent = true,
        completed = false,
        hint = "The app is still handling this action. It may have opened a dialog: call desktop_windows. Check the result before you repeat the action."
    });

    private static string? OptionalString(JsonElement item, string name) =>
        item.TryGetProperty(name, out _) ? ReadString(item, name) : null;

    private static string ReadString(JsonElement item, string name) => item.GetProperty(name).GetString()
        ?? throw new ArgumentException($"A string is required for {name}.");

    private static JsonElement Schema(string value)
    {
        using var schema = JsonDocument.Parse(value);
        return schema.RootElement.Clone();
    }

    private static object Describe(object value) => new { content = new[] { Text(JsonSerializer.Serialize(value, Json)) } };
    private static object Text(string text) => new { type = "text", text };

    private static void WriteResult(TextWriter writer, JsonElement id, object result)
        => writer.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, Json));
    private static void WriteError(TextWriter writer, JsonElement? id, int code, string message)
        => writer.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, Json));

    private sealed record Tool(string Name, string Description, string Schema);
}
