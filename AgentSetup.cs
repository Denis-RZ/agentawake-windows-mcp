using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

internal static class AgentSetup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "AgentAwake";
    private const string CreatedFile = "$file";
    private const string CreatedHookObject = "$hooks";
    private static readonly string[] CodexEvents = ["UserPromptSubmit", "Stop", "Interrupt", "SessionEnd"];
    private static readonly string[] ClaudeEvents =
        ["UserPromptSubmit", "Stop", "StopFailure", "SessionEnd", "Notification", "SubagentStart", "SubagentStop", "PostToolUse"];
    private const string BatteryHookFile = "BatteryHook.cmd";
    private const string KeepDisplayPreference = "keepDisplayOn";
    private static string SettingsPath => Path.Combine(AppContext.BaseDirectory, "settings.json");
    private static string RunCommand => $"\"{Application.ExecutablePath}\"";

    private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerOptions.Default)
    {
        WriteIndented = true,
        // Keep other people's commands readable: the default also escapes quotes, & and every non-English letter.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static int Run(string[] args)
    {
        string errorLog = Path.Combine(AppContext.BaseDirectory, "setup-error.log");
        try
        {
            switch (args[0])
            {
                case "--configure":
                    if (args.Skip(1).Any(option => option is not ("--codex" or "--claude" or "--autostart")))
                        return 2;
                    Configure(args.Contains("--codex"), args.Contains("--claude"), args.Contains("--autostart"));
                    break;
                case "--unconfigure":
                    Configure(codex: false, claude: false, autoStart: false);
                    break;
                case "--stop":
                    StopInstalledProcesses(includeServers: true);
                    break;
                case "--stop-tray":
                    StopInstalledProcesses(includeServers: false);
                    break;
                default:
                    return 2;
            }
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or JsonException or InvalidOperationException or Win32Exception or System.Security.SecurityException
            or AggregateException)
        {
            try
            {
                File.WriteAllText(errorLog, ex.ToString());
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
            {
            }
            return 1;
        }
    }

    public static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(RunName) as string, RunCommand, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetAutoStart(bool enabled)
    {
        if (!enabled && !IsAutoStartEnabled())
            return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(RunName, RunCommand, RegistryValueKind.String);
        else if (string.Equals(key.GetValue(RunName) as string, RunCommand, StringComparison.OrdinalIgnoreCase))
            key.DeleteValue(RunName, throwOnMissingValue: false);
    }

    public static bool ReadKeepDisplay()
    {
        var settings = ReadSettings();
        return settings[KeepDisplayPreference] is JsonValue value && value.TryGetValue<bool>(out bool enabled) && enabled;
    }

    public static void SaveKeepDisplay(bool enabled) => UpdateSettings(settings => settings[KeepDisplayPreference] = enabled);

    public static LowBatterySettings ReadLowBattery(PowerCapabilities power) => LowBatterySettings.Read(ReadSettings(), power);

    public static void SaveLowBattery(LowBatterySettings value) => UpdateSettings(value.Write);

    private static JsonObject ReadSettings()
    {
        string path = SettingsPath;
        return ParseConfig(ReadBytes(path), path);
    }

    private static void UpdateSettings(Action<JsonObject> change)
    {
        string path = SettingsPath;
        byte[]? before = ReadBytes(path);
        var settings = ParseConfig(before, path);
        change(settings);
        byte[] after = Encoding.UTF8.GetBytes(settings.ToJsonString(WriteOptions) + Environment.NewLine);
        if (!SameBytes(before, after))
            ReplaceConfig(path, before, after);
    }

    private static void Configure(bool codex, bool claude, bool autoStart)
    {
        // Remember which containers were created by this install so uninstall can keep
        // pre-existing empty groups and remove files that contain only our additions.
        string statePath = Path.Combine(AppContext.BaseDirectory, "registered-hooks.json");
        byte[]? stateBefore = ReadBytes(statePath);
        var ownership = stateBefore is null ? new Dictionary<string, HashSet<string>>()
            : JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(stateBefore)
                ?? throw new JsonException("Expected hook ownership data.");
        var codexChange = PrepareAgentChange(HookConfigPath("codex"), "codex", codex, Hooks("codex", codex), ownership);
        var claudeChange = PrepareAgentChange(HookConfigPath("claude"), "claude", claude, Hooks("claude", claude), ownership);
        byte[]? stateAfter = ownership.Count == 0 ? null : JsonSerializer.SerializeToUtf8Bytes(ownership, WriteOptions);
        ConfigChange? stateChange = SameBytes(stateBefore, stateAfter) ? null : new(statePath, stateBefore, stateAfter);
        var pending = new[] { codexChange, claudeChange, stateChange };

        var applied = new Stack<ConfigChange>();
        try
        {
            foreach (var change in pending)
            {
                if (change is null)
                    continue;
                // Rewriting the file drops its comments and layout, so keep the version from before our hooks.
                string backup = change.Path + ".agentawake.bak";
                if (change != stateChange && change.Before is not null && !File.Exists(backup)
                    && !Encoding.UTF8.GetString(change.Before).Contains(Path.GetFileName(HookScriptPath), StringComparison.Ordinal))
                    File.WriteAllBytes(backup, change.Before);
                ReplaceConfig(change.Path, change.Before, change.After);
                applied.Push(change);
            }
            SetAutoStart(autoStart);
            // Codex asks the user to review changed hooks again, so the battery hook is
            // confirmed only after Codex runs the registered version.
            if (codexChange is not null)
                ForgetCodexBatteryHook();
        }
        catch (Exception error)
        {
            var rollbackErrors = new List<Exception>();
            foreach (var change in applied)
            {
                try
                {
                    ReplaceConfig(change.Path, change.After, change.Before);
                }
                catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
                {
                    rollbackErrors.Add(rollbackError);
                }
            }
            if (rollbackErrors.Count > 0)
            {
                rollbackErrors.Insert(0, error);
                throw new AggregateException("AgentAwake could not restore all configuration files.", rollbackErrors);
            }
            throw;
        }
    }

    public static string[] MissingHooks(string agent)
    {
        string path = HookConfigPath(agent);
        var hooks = ReadHookGroups(ReadBytes(path), path);
        return Hooks(agent, enabled: true).Where(spec =>
        {
            if (hooks[spec.Event] is null)
                return true;
            if (hooks[spec.Event] is not JsonArray groups)
                throw new JsonException($"Expected an array for {spec.Event} in {path}.");
            return !groups.OfType<JsonObject>()
                .SelectMany(group => (group["hooks"] as JsonArray)?.OfType<JsonObject>() ?? [])
                .Any(handler => Match(handler, spec.Command) == HookMatch.Same
                    && (agent != "codex" || handler["commandWindows"] is null
                        || JsonNode.DeepEquals(handler["commandWindows"], handler["command"])));
        }).Select(spec => spec.Label).ToArray();
    }

    public static bool HookScriptExists() => File.Exists(HookScriptPath) && File.Exists(BatteryHookPath);

    /// <summary>
    /// Codex runs a new or changed hook only after the user trusts it in /hooks. The battery hook
    /// leaves a mark the first time Codex runs it, so a registered hook without the mark is still
    /// waiting for that review, or for the first Codex tool call after it.
    /// </summary>
    public static bool CodexBatteryHookAwaitsTrust()
    {
        if (File.Exists(CodexMarkPath))
            return false;
        string path = HookConfigPath("codex");
        var groups = ReadHookGroups(ReadBytes(path), path)["PostToolUse"] as JsonArray;
        string command = BatteryCommand("codex");
        return groups?.OfType<JsonObject>()
            .SelectMany(group => (group["hooks"] as JsonArray)?.OfType<JsonObject>() ?? [])
            .Any(handler => Match(handler, command) == HookMatch.Same) == true;
    }

    public static bool CodexBatteryHookConfirmed() => File.Exists(CodexMarkPath);

    private static string CodexMarkPath => Path.Combine(AppContext.BaseDirectory, "battery-hook-codex.ok");

    /// <summary>
    /// Setup moves the previous executable aside while desktop MCP servers still run from it.
    /// Deletes the copies whose servers have ended; a copy in use stays until a later start.
    /// </summary>
    public static void RemoveMovedCopies()
    {
        try
        {
            foreach (string path in Directory.EnumerateFiles(AppContext.BaseDirectory, "AgentAwake.*.old.exe"))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void ForgetCodexBatteryHook()
    {
        try
        {
            File.Delete(CodexMarkPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stale mark only hides the review reminder; the hook itself is unaffected.
        }
    }

    /// <summary>
    /// The hooks AgentAwake registers for an agent. The battery hook runs after every tool call,
    /// so it is installed only on computers with a battery; removal always covers every hook.
    /// </summary>
    private static HookSpec[] Hooks(string agent, bool enabled)
    {
        string[] events = agent == "codex" ? CodexEvents : ClaudeEvents;
        var hooks = events.Select(name => new HookSpec(name, HookCommand(agent),
            name switch
            {
                "Notification" => "idle_prompt",
                "PostToolUse" => "CronDelete|TaskStop",
                _ => null
            },
            name is "Interrupt" or "SessionEnd" ? 3 : 5, name)).ToList();
        if (!enabled || BatteryStatus.Read().HasBattery)
            hooks.Add(new HookSpec("PostToolUse", BatteryCommand(agent), "*", 5, $"PostToolUse ({BatteryHookFile})"));
        return hooks.ToArray();
    }

    // Codex runs hooks in its own shell, PowerShell or cmd on Windows, so the script goes
    // through cmd.exe, which both of them start the same way. Claude Code runs hooks in
    // Git Bash, which would turn /d and /c into paths, so it gets the bare script path.
    // Codex also passes its name so the hook can confirm that Codex trusted and ran it.
    private static string BatteryCommand(string agent) =>
        agent == "codex" ? $"cmd.exe /d /c {BatteryHookCommand} codex" : BatteryHookCommand;

    private sealed record HookSpec(string Event, string Command, string? Matcher, int Timeout, string Label);

    private static string HookConfigPath(string agent)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return agent == "codex"
            ? Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(profile, ".codex"), "hooks.json")
            : Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(profile, ".claude"), "settings.json");
    }

    private static string HookScriptPath => Path.Combine(AppContext.BaseDirectory, "Hook.ps1");

    private static string HookCommand(string agent) =>
        $"powershell.exe -NoProfile -NonInteractive {(ScriptsAllowed() ? "" : "-ExecutionPolicy Bypass ")}{HookArguments(agent)}";

    private static string HookArguments(string agent) => $"-File \"{HookScriptPath.Replace('\\', '/')}\" {agent}";

    /// <summary>
    /// Windows blocks scripts for a user until a policy allows them. Where one does, the hook keeps the
    /// command without Bypass, because Codex asks the user to review a hook again after any change to it.
    /// </summary>
    private static bool ScriptsAllowed()
    {
        const string path = @"Software\Microsoft\PowerShell\1\ShellIds\Microsoft.PowerShell";
        using var user = Registry.CurrentUser.OpenSubKey(path);
        using var machine = Registry.LocalMachine.OpenSubKey(path);
        string? policy = user?.GetValue("ExecutionPolicy") as string ?? machine?.GetValue("ExecutionPolicy") as string;
        return policy?.ToLowerInvariant() is "remotesigned" or "unrestricted" or "bypass";
    }

    private static string BatteryHookPath => Path.Combine(AppContext.BaseDirectory, BatteryHookFile);

    // A batch script starts in a few milliseconds; PowerShell would add a quarter of a second
    // to every tool call.
    private static string BatteryHookCommand => $"\"{BatteryHookPath.Replace('\\', '/')}\"";

    private static JsonObject ParseConfig(byte[]? content, string path) => content is null ? new JsonObject()
        : JsonNode.Parse(Encoding.UTF8.GetString(content).TrimStart('\uFEFF'),
            documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            }) as JsonObject ?? throw new JsonException($"Expected a JSON object in {path}.");

    private static JsonObject ReadHookGroups(byte[]? content, string path)
    {
        var root = ParseConfig(content, path);
        return !root.ContainsKey("hooks") ? new JsonObject()
            : root["hooks"] as JsonObject ?? throw new JsonException($"Expected an object in the hooks property of {path}.");
    }

    private static ConfigChange? PrepareAgentChange(string path, string agent, bool enabled, HookSpec[] specs,
        Dictionary<string, HashSet<string>> ownership)
    {
        path = Path.GetFullPath(path);
        if (!ownership.TryGetValue(path, out var created))
            created = new HashSet<string>();
        var change = PrepareChange(path, agent, enabled, specs, created);
        if (enabled && created.Count > 0)
            ownership[path] = created;
        else
            ownership.Remove(path);
        return change;
    }

    private static ConfigChange? PrepareChange(string path, string agent, bool enabled, HookSpec[] specs,
        HashSet<string> created)
    {
        byte[]? before = ReadBytes(path);
        var root = ParseConfig(before, path);

        bool hadHooks = root.ContainsKey("hooks");
        var hooks = root["hooks"] as JsonObject;
        if (hadHooks && hooks is null)
            throw new JsonException($"Expected an object in the hooks property of {path}.");
        if (!enabled && hooks is null)
            return null;
        hooks ??= new JsonObject();

        bool changed = false;
        foreach (var spec in specs)
        {
            string name = spec.Event;
            string command = spec.Command;
            var groups = hooks[name] as JsonArray;
            if (hooks.ContainsKey(name) && groups is null)
                throw new JsonException($"Expected an array for {name} in {path}.");

            bool exists = false;
            bool removedFromEvent = false;
            if (groups is not null)
            {
                for (int groupIndex = groups.Count - 1; groupIndex >= 0; groupIndex--)
                {
                    if (groups[groupIndex] is not JsonObject group || group["hooks"] is not JsonArray handlers)
                        continue;
                    bool removedFromGroup = false;
                    for (int i = handlers.Count - 1; i >= 0; i--)
                    {
                        if (handlers[i] is not JsonObject handler)
                            continue;
                        var match = Match(handler, command);
                        if (match == HookMatch.None)
                            continue;
                        exists = true;
                        if (!enabled)
                        {
                            handlers.RemoveAt(i);
                            removedFromGroup = true;
                            removedFromEvent = true;
                        }
                        else if (match == HookMatch.Earlier)
                        {
                            // An upgrade changes the command in place and keeps the user's other settings.
                            handler["command"] = command;
                            if (agent == "codex")
                                handler["commandWindows"] = command;
                            changed = true;
                        }
                    }
                    if (removedFromGroup && handlers.Count == 0)
                        groups.RemoveAt(groupIndex);
                }
            }
            if (enabled && !exists)
            {
                var handler = new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = command,
                    ["timeout"] = spec.Timeout
                };
                if (agent == "codex")
                    handler["commandWindows"] = command;
                var group = new JsonObject { ["hooks"] = new JsonArray(handler) };
                if (spec.Matcher is not null)
                    group["matcher"] = spec.Matcher;

                if (groups is null)
                {
                    groups = new JsonArray();
                    hooks[name] = groups;
                    created.Add(name);
                }
                groups.Add(group);
                changed = true;
            }
            if (removedFromEvent)
            {
                if (created.Contains(name) && groups?.Count == 0)
                    hooks.Remove(name);
                changed = true;
            }
        }

        if (!changed)
            return null;
        if (enabled)
        {
            if (before is null)
                created.Add(CreatedFile);
            if (!hadHooks)
            {
                root["hooks"] = hooks;
                created.Add(CreatedHookObject);
            }
        }
        else if (hooks.Count == 0 && created.Contains(CreatedHookObject))
        {
            root.Remove("hooks");
        }

        byte[]? after = !enabled && root.Count == 0 && created.Contains(CreatedFile)
            ? null : Encoding.UTF8.GetBytes(root.ToJsonString(WriteOptions) + Environment.NewLine);
        return new ConfigChange(path, before, after);
    }

    private enum HookMatch { None, Same, Earlier }

    /// <summary>
    /// Whether a registered handler is this command, or the same script registered in another
    /// form: by an earlier version, or under a different PowerShell execution policy.
    /// </summary>
    private static HookMatch Match(JsonObject handler, string command)
    {
        if (handler["type"] is not JsonValue type || !type.TryGetValue<string>(out string? kind) || kind != "command"
            || handler["command"] is not JsonValue value || !value.TryGetValue<string>(out string? registered))
            return HookMatch.None;
        if (string.Equals(registered, command, StringComparison.Ordinal))
            return HookMatch.Same;
        return new[] { BatteryHookCommand, HookArguments("claude"), HookArguments("codex") }.Any(script =>
            command.Contains(script, StringComparison.Ordinal) && registered.Contains(script, StringComparison.Ordinal))
            ? HookMatch.Earlier : HookMatch.None;
    }

    private static byte[]? ReadBytes(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool SameBytes(byte[]? first, byte[]? second) => first is null
        ? second is null : second is not null && first.AsSpan().SequenceEqual(second);

    private static void ReplaceConfig(string path, byte[]? expected, byte[]? replacement)
    {
        byte[]? current = ReadBytes(path);
        if (!SameBytes(current, expected))
            throw new IOException($"The configuration changed during setup: {path}");

        if (replacement is null)
        {
            File.Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(stage, replacement);
            if (current is not null)
                File.Replace(stage, path, null);
            else
                File.Move(stage, path);
        }
        finally
        {
            if (File.Exists(stage))
                File.Delete(stage);
        }
    }

    /// <summary>
    /// Stops AgentAwake processes started from this folder, including copies of an earlier version
    /// that setup moved aside. An upgrade stops only the tray: desktop MCP servers keep serving
    /// their open agent sessions from the moved copy until those sessions end.
    /// </summary>
    private static void StopInstalledProcesses(bool includeServers)
    {
        using var current = Process.GetCurrentProcess();
        string folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        foreach (var (pid, entry) in ProcessTable.Snapshot())
        {
            if (pid == current.Id || !entry.Executable.StartsWith("AgentAwake", StringComparison.OrdinalIgnoreCase))
                continue;
            // Chats waiting for a handed-over task keep waiting through an upgrade as well.
            string command = includeServers ? "" : ProcessTable.CommandLine(pid) ?? "";
            if (command.Contains("--desktop-mcp", StringComparison.Ordinal) || command.Contains("--team-wait", StringComparison.Ordinal))
                continue;
            Process process;
            try
            {
                process = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                continue;
            }
            using (process)
            {
                if (process.SessionId != current.SessionId)
                    continue;
                try
                {
                    if (!string.Equals(Path.GetDirectoryName(process.MainModule?.FileName), folder, StringComparison.OrdinalIgnoreCase))
                        continue;
                    process.Kill();
                    if (!process.WaitForExit(5000))
                        throw new IOException("The installed AgentAwake process did not exit.");
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
            }
        }
    }

    private sealed record ConfigChange(string Path, byte[]? Before, byte[]? After);
}
