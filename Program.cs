using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--desktop-mcp", "claude" or "codex"])
            return DesktopMcp.Run(args[1]);
        if (args.Length > 0 && args[0].StartsWith("--team", StringComparison.Ordinal))
            return TeamEntry.Run(args);
        if (args.Length > 0)
            return AgentSetup.Run(args);

        var sessionId = Process.GetCurrentProcess().SessionId;
        var pipeName = $"AgentAwake-{sessionId}";
        using var mutex = new Mutex(true, $@"Local\{pipeName}", out bool firstInstance);
        if (!firstInstance)
            return TeamEntry.Run(["--team"]);

        ApplicationConfiguration.Initialize();
        using var app = new AwakeTray(pipeName, TrayLanguage.ForWindowsDisplayLanguage());
        Application.Run(app);
        return 0;
    }
}

internal sealed partial class AwakeTray : ApplicationContext
{
    private readonly TrayLanguage text;
    private readonly string logPath = Path.Combine(AppContext.BaseDirectory, "activity.log");
    private readonly object logLock = new();
    private readonly TimeSpan grace = ReadGrace();
    private readonly Dictionary<(string Agent, string Session, string? Subagent), ActiveTurn> active = new();
    private readonly Dictionary<(string Agent, string Session), SessionNote> notes = new();
    private readonly Dictionary<string, DateTime> lastHookEvents = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly Control dispatch = new();
    private readonly DisplayMonitor monitor;
    private readonly NotifyIcon tray;
    private readonly Icon idleIcon = CreateTrayIcon(Color.FromArgb(100, 113, 131));
    private readonly Icon workingIcon = CreateTrayIcon(Color.FromArgb(21, 146, 76));
    private readonly Icon waitingIcon = CreateTrayIcon(Color.FromArgb(211, 128, 13));
    private readonly Icon errorIcon = CreateTrayIcon(Color.FromArgb(193, 50, 55));
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem status = new() { Enabled = false };
    private readonly ToolStripMenuItem desktops = new() { Enabled = false, Visible = false };
    private readonly ToolStripMenuItem agents;
    private readonly ToolStripMenuItem hookStatus;
    private readonly ToolStripMenuItem installation;
    private readonly Bitmap workingDot;
    private readonly Bitmap idleDot;
    private readonly ToolStripMenuItem display;
    private readonly ToolStripMenuItem autoStart;
    private readonly ToolStripMenuItem allowSleep;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private long? finishedAt;
    private PowerRequest? request;
    private bool requestError;
    private bool disposed;

    public AwakeTray(string pipeName, TrayLanguage text)
    {
        this.text = text;
        display = new ToolStripMenuItem(text.KeepDisplay) { Checked = ReadKeepDisplay() };
        autoStart = new ToolStripMenuItem(text.AutoStart);
        allowSleep = new ToolStripMenuItem(text.AllowSleep);
        agents = new ToolStripMenuItem(text.Agents);
        hookStatus = new ToolStripMenuItem(text.HookStatus);
        installation = new ToolStripMenuItem(text.Installation);
        installation.DropDownItems.Add(Info(text.Installation));
        installation.DropDownOpening += (_, _) => RefreshInstallation();
        workingDot = workingIcon.ToBitmap();
        idleDot = idleIcon.ToBitmap();
        _ = dispatch.Handle;
        menu.Items.AddRange([status, CreateCodexReviewItem(), agents, hookStatus, installation, desktops, new ToolStripSeparator(), autoStart, display, allowSleep,
            CreateLowBatteryItem(), teamMenu,
            new ToolStripMenuItem(text.Exit, null, (_, _) => ExitThread())]);
        tray = new NotifyIcon { ContextMenuStrip = menu, Icon = idleIcon, Visible = true };
        dispatch.BeginInvoke(StartTeam);
        tray.BalloonTipShown += (_, _) => Log("Windows displayed a task-start notification");
        menu.Opening += (_, _) =>
        {
            BuildAgentsMenu();
            RefreshHookStatus();
            RefreshAutoStart();
            RefreshCodexReview();
            int count = HiddenWorkspace.CountActiveDesktops();
            desktops.Visible = count > 0;
            desktops.Text = string.Format(text.HiddenDesktops, count);
        };
        autoStart.Click += (_, _) => ToggleAutoStart();
        display.Click += (_, _) => ToggleKeepDisplay();
        allowSleep.Click += (_, _) =>
        {
            foreach (var turn in active.Values)
                turn.Owner?.Dispose();
            active.Clear();
            ClearPendingClaudeWork();
            finishedAt = null;
            Log("Manual release");
            RefreshState();
        };
        timer.Tick += (_, _) => Tick();
        monitor = new DisplayMonitor(Log, ReapplyPowerRequest);
        Log($"Started (grace {grace.TotalSeconds:g} s, keep display {(display.Checked ? "on" : "off")})");
        AgentSetup.RemoveMovedCopies();
        RefreshState();
        timer.Start();
        _ = Task.Run(() => ListenAsync(pipeName, shutdown.Token));
    }

    private void RefreshAutoStart() => autoStart.Checked = AgentSetup.IsAutoStartEnabled();

    private void RefreshHookStatus()
    {
        foreach (var item in hookStatus.DropDownItems.Cast<ToolStripItem>().ToArray())
            item.Dispose();
        foreach (string agent in new[] { "codex", "claude" })
        {
            string state = lastHookEvents.TryGetValue(agent, out var received)
                ? received.ToString("g") : text.NoHookEvents;
            hookStatus.DropDownItems.Add(Info($"{AgentName(agent)} — {state}"));
        }
    }

    private void RefreshInstallation()
    {
        foreach (var item in installation.DropDownItems.Cast<ToolStripItem>().ToArray())
            item.Dispose();

        string? trayVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3);
        installation.DropDownItems.Add(Info(string.Format(text.TrayVersion, trayVersion)));
        if (!AgentSetup.HookScriptExists())
            installation.DropDownItems.Add(Info(string.Format(text.MissingHooks, "Hook.ps1")));

        var servers = RunningMcpVersions();
        foreach (string agent in new[] { "codex", "claude" })
        {
            string title = AgentName(agent);
            var versions = servers[agent].Distinct().ToArray();
            string mcp = versions.Length == 0 ? text.McpNotRunning : string.Join(", ", versions);
            if (trayVersion is not null && versions.Any(version =>
                version != text.CheckUnavailable && version != trayVersion))
                mcp += $" ({text.McpVersionMismatch})";
            installation.DropDownItems.Add(Info($"{title} MCP — {mcp}"));

            string hooks;
            try
            {
                string[] missing = AgentSetup.MissingHooks(agent);
                hooks = missing.Length == 0 ? text.HooksRegistered
                    : string.Format(text.MissingHooks, string.Join(", ", missing));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or System.Security.SecurityException or ArgumentException)
            {
                hooks = text.CheckUnavailable;
            }
            installation.DropDownItems.Add(Info($"{title} — {hooks}"));
        }

        if (CodexReviewPending() is bool awaiting)
        {
            string battery = awaiting ? text.LowBattery.CodexAwaiting : text.LowBattery.CodexConfirmed;
            if (awaiting || AgentSetup.CodexBatteryHookConfirmed())
                installation.DropDownItems.Add(Info($"Codex — {battery}"));
        }
    }

    private ILookup<string, string> RunningMcpVersions()
    {
        using var current = Process.GetCurrentProcess();
        int session = current.SessionId;
        var servers = new List<(string Agent, string Version)>();
        foreach (var process in Process.GetProcessesByName(current.ProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.Id == current.Id || process.SessionId != session)
                        continue;
                    string command = ProcessTable.CommandLine(process.Id) ?? "";
                    var match = Regex.Match(command, """\s"?--desktop-mcp"?\s+"?(codex|claude)"?\s*$""");
                    if (!match.Success)
                        continue;
                    string version = process.MainModule?.FileVersionInfo.ProductVersion?.Split('+')[0]
                        ?? text.CheckUnavailable;
                    servers.Add((match.Groups[1].Value, version));
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // A server can disconnect between process enumeration and reading its metadata.
                }
            }
        }
        return servers.ToLookup(server => server.Agent, server => server.Version);
    }

    private void ToggleAutoStart()
    {
        try
        {
            AgentSetup.SetAutoStart(!autoStart.Checked);
            RefreshAutoStart();
            Log($"Autostart {(autoStart.Checked ? "enabled" : "disabled")}");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Log("Autostart change failed");
            MessageBox.Show(text.AutoStartError, "AgentAwake",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private bool ReadKeepDisplay()
    {
        try
        {
            return AgentSetup.ReadKeepDisplay();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"Keep display setting could not be read ({ex.GetType().Name})");
            return false;
        }
    }

    private void ToggleKeepDisplay()
    {
        bool enabled = !display.Checked;
        try
        {
            AgentSetup.SaveKeepDisplay(enabled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"Keep display setting could not be saved ({ex.GetType().Name})");
            MessageBox.Show(text.DisplaySettingError, "AgentAwake", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        display.Checked = enabled;
        Log($"Keep display {(enabled ? "enabled" : "disabled")}");
        RefreshState();
    }

    private static Icon CreateTrayIcon(Color color)
    {
        using var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var background = new SolidBrush(color);
        using var glyph = new Pen(Color.White, 2.7f)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round
        };
        graphics.FillEllipse(background, 1, 1, 30, 30);
        graphics.DrawArc(glyph, 8, 9, 16, 16, -50, 280);
        graphics.DrawLine(glyph, 16, 6, 16, 15);
        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);

    private static TimeSpan ReadGrace()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "settings.json");
        if (File.Exists(path))
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(path));
                if (json.RootElement.TryGetProperty("graceSeconds", out var value)
                    && value.TryGetInt32(out var seconds) && seconds is >= 1 and <= 86400)
                    return TimeSpan.FromSeconds(seconds);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
            }
        }
        return TimeSpan.FromMinutes(15);
    }

    private async Task ListenAsync(string pipeName, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stopping);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var reader = new StreamReader(server, leaveOpen: true);
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line is null || line.Length > 8192)
                {
                    Log("Hook event rejected (missing or oversized payload)");
                    continue;
                }
                var signal = JsonSerializer.Deserialize<HookSignal>(line);
                if (signal is null || !signal.IsValid)
                {
                    Log("Hook event rejected (invalid fields)");
                    continue;
                }

                bool findOwner = signal.Event is "UserPromptSubmit" or "SubagentStart" || signal.Pending is not null;
                Process? owner = findOwner ? ProcessAncestry.FindAgent(server, signal.Agent) : null;
                try
                {
                    await dispatch.InvokeAsync(() => ApplySignal(signal, owner));
                }
                catch (OperationCanceledException)
                {
                    owner?.Dispose();
                    throw;
                }
                await server.WriteAsync("1"u8.ToArray(), timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
            {
                if (stopping.IsCancellationRequested)
                    return;
                Log($"Hook delivery failed ({ex.GetType().Name})");
            }
        }
    }

    private void ApplySignal(HookSignal signal, Process? owner)
    {
        var key = (signal.Agent, signal.Session, signal.Subagent);
        bool notifyStart = false;
        string? prompt = AgentScanner.CleanPrompt(signal.Prompt);
        RememberSession(signal, owner, prompt);
        if (signal.Agent == "claude")
            TrackPendingClaudeWork(signal, owner);
        if (signal.Event == "SubagentStart")
        {
            notifyStart = !active.Keys.Any(work => work.Agent == signal.Agent && work.Session == signal.Session);
            if (active.TryAdd(key, new ActiveTurn(null, owner, DateTime.Now)))
                finishedAt = null;
            else
                owner?.Dispose();
        }
        else if (signal.Event == "UserPromptSubmit")
        {
            notifyStart = !active.TryGetValue(key, out var previous) || previous.Id != signal.Turn;
            previous?.Owner?.Dispose();
            active[key] = new ActiveTurn(signal.Turn, owner,
                previous is not null && previous.Id == signal.Turn ? previous.Started : DateTime.Now);
            finishedAt = null;
        }
        else if (signal.Event == "SessionEnd")
        {
            foreach (var work in active.Keys.Where(work => work.Agent == signal.Agent && work.Session == signal.Session).ToArray())
                RemoveTurn(work);
            notes.Remove((signal.Agent, signal.Session));
        }
        else if (signal.Event == "SubagentStop"
            || (signal.Event is "Stop" or "StopFailure" or "Interrupt"
                && active.TryGetValue(key, out var current) && signal.Turn == current.Id))
        {
            RemoveTurn(key);
        }

        lastHookEvents[signal.Agent] = DateTime.Now;
        Log($"{signal.Agent} {signal.Event}, active={active.Count}, pending={pendingClaude.Count}");
        RefreshState();
        RemindCodexReview(signal);

        if (notifyStart)
        {
            string message = prompt is null
                ? string.Format(text.TaskStarted, AgentName(signal.Agent))
                : string.Format(text.TaskStartedWith, AgentName(signal.Agent), AgentScanner.Shorten(prompt, 120));
            tray.ShowBalloonTip(0, "AgentAwake", message, ToolTipIcon.Info);
            Log($"{signal.Agent} task-start notification requested");
        }
    }

    private void RememberSession(HookSignal signal, Process? owner, string? prompt)
    {
        if (signal.Event == "SessionEnd")
            return;
        var noteKey = (signal.Agent, signal.Session);
        if (!notes.TryGetValue(noteKey, out var note))
            notes[noteKey] = note = new SessionNote(signal.Agent, signal.Session);
        note.LastSeen = DateTime.Now;
        if (owner is not null && signal.Subagent is null)
        {
            try
            {
                note.OwnerStarted = owner.StartTime;
                note.OwnerPid = owner.Id;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }
        }
        if (prompt is not null)
            note.Prompt = prompt;
        if (!string.IsNullOrEmpty(signal.Transcript))
            note.Transcript = signal.Transcript;
    }

    private DateTime? WorkingSince(string agent, string session)
    {
        var turns = active.Where(work => work.Key.Agent == agent && work.Key.Session == session).ToArray();
        return turns.Length == 0 ? null : turns.Min(work => work.Value.Started);
    }

    private void BuildAgentsMenu()
    {
        foreach (var old in agents.DropDownItems.Cast<ToolStripItem>().ToArray())
            old.Dispose();
        agents.DropDownItems.Clear();

        foreach (var (key, note) in notes.ToArray())
        {
            bool gone = note.OwnerPid is int pid
                ? ProcessTable.StartTime(pid) is not DateTime started
                    || note.OwnerStarted is not DateTime known || Math.Abs((started - known).TotalSeconds) >= 2
                : DateTime.Now - note.LastSeen > TimeSpan.FromDays(1);
            if (gone)
                notes.Remove(key);
        }

        List<AgentProcess> found;
        try
        {
            found = AgentScanner.Scan(notes.Values, WorkingSince);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log($"Agent scan failed: {ex.GetType().Name}");
            found = [];
        }

        agents.Text = found.Count == 0 ? text.Agents : $"{text.Agents} ({found.Count})";
        if (found.Count == 0)
        {
            agents.DropDownItems.Add(new ToolStripMenuItem(text.NoAgents) { Enabled = false });
            return;
        }
        foreach (var process in found)
            agents.DropDownItems.Add(AgentItem(process));
    }

    private ToolStripMenuItem AgentItem(AgentProcess process)
    {
        string name = AgentName(process.Agent);
        var item = new ToolStripMenuItem { Image = process.Working ? workingDot : idleDot };
        var details = item.DropDownItems;
        string label;
        if (process.Agent == "claude")
        {
            var task = process.Tasks.FirstOrDefault();
            label = TaskLabel(task);
            item.Text = MenuText($"{name} — {label} — {State(task?.WorkingSince, task?.Session)}");
            if (task?.Prompt is { } prompt)
                details.Add(Info(string.Format(text.LastRequest, AgentScanner.Shorten(prompt, 100))));
            else if (task is null)
                details.Add(Info(text.NoTask));
        }
        else
        {
            label = $"{name} ({process.Host})";
            var since = process.Tasks.Select(task => task.WorkingSince).Where(time => time is not null).Min();
            item.Text = MenuText($"{label} — {State(since)}");
            var tasks = process.Tasks
                .OrderByDescending(task => task.WorkingSince is not null)
                .Take(8)
                .ToList();
            foreach (var task in tasks)
            {
                var line = Info($"{TaskLabel(task)} — {State(task.WorkingSince)}");
                line.Image = task.WorkingSince is null ? idleDot : workingDot;
                details.Add(line);
            }
            if (tasks.Count == 0)
                details.Add(Info(text.NoTask));
        }
        if (process.Folder is { Length: > 0 } folder)
            details.Add(Info(folder));
        details.Add(Info(string.Format(text.ProcessInfo, process.Host, process.Pid, process.Started)));

        if (process.Commands.Count > 0)
        {
            details.Add(new ToolStripSeparator());
            details.Add(Info(string.Format(text.Commands, process.Commands.Count)));
            foreach (var command in process.Commands)
            {
                details.Add(new ToolStripMenuItem(MenuText(string.Format(text.CommandItem, command.Text, command.Started)),
                    null, (_, _) => StopCommands(process, [command])) { ToolTipText = text.StopCommand });
            }
            if (process.Commands.Count > 1)
                details.Add(new ToolStripMenuItem(text.StopAllCommands, null, (_, _) => StopCommands(process, process.Commands)));
        }
        details.Add(new ToolStripSeparator());
        details.Add(new ToolStripMenuItem(text.EndAgent, null, (_, _) => EndAgent(process, label)));
        return item;
    }

    private string TaskLabel(AgentTask? task) => AgentScanner.Shorten(
        task?.Title ?? task?.Prompt ?? text.NoTask, 60);

    private string State(DateTime? since, string? claudeSession = null)
    {
        if (since is not DateTime start)
            return claudeSession is not null && pendingClaude.TryGetValue(claudeSession, out var pending)
                ? PendingStatus([pending]) : text.AgentIdle;
        var elapsed = DateTime.Now - start;
        string duration = elapsed.TotalHours >= 1
            ? string.Format(text.Hours, (int)elapsed.TotalHours, elapsed.Minutes)
            : string.Format(text.Minutes, Math.Max(1, (int)elapsed.TotalMinutes));
        return string.Format(text.AgentWorking, duration);
    }

    private static ToolStripMenuItem Info(string value) => new(MenuText(value)) { Enabled = false };

    private static string MenuText(string value) => value.Replace("&", "&&");

    private void StopCommands(AgentProcess process, IReadOnlyList<AgentCommand> commands)
    {
        string list = string.Join(Environment.NewLine, commands.Select(command => "• " + command.Text));
        if (!Confirm(string.Format(text.StopCommandsConfirm, list)))
            return;
        int stopped = commands.Count(command => AgentScanner.Kill(command.Pid, command.Started));
        Log($"{process.Agent} {process.Pid}: stopped {stopped} of {commands.Count} commands");
        if (stopped < commands.Count)
            MessageBox.Show(text.KillFailed, "AgentAwake", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void EndAgent(AgentProcess process, string label)
    {
        string question = process.Agent == "claude"
            ? string.Format(text.EndClaudeConfirm, label)
            : string.Format(text.EndCodexConfirm, label, process.Tasks.Count);
        if (!Confirm(question))
            return;
        bool ended = AgentScanner.Kill(process.Pid, process.Started);
        Log($"{process.Agent} {process.Pid}: {(ended ? "ended by the user" : "end failed")}");
        if (!ended)
            MessageBox.Show(text.KillFailed, "AgentAwake", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Tick();
    }

    private static bool Confirm(string question) =>
        MessageBox.Show(question, "AgentAwake", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void RemoveTurn((string Agent, string Session, string? Subagent) key)
    {
        if (!active.Remove(key, out var turn))
            return;
        turn.Owner?.Dispose();
        if (active.Count == 0)
            finishedAt = Stopwatch.GetTimestamp();
    }

    private static readonly TimeSpan UnownedTurnLimit = TimeSpan.FromHours(12);

    private void Tick()
    {
        RemoveExitedClaudeWork();
        foreach (var (key, turn) in active.ToArray())
        {
            if (turn.Owner?.HasExited == true)
            {
                RemoveTurn(key);
                Log($"{key.Agent} process exited, active={active.Count}");
            }
            else if (turn.Owner is null && DateTime.Now - turn.Started > UnownedTurnLimit)
            {
                // Without a known process there is nothing to show that the agent was closed.
                RemoveTurn(key);
                Log($"{key.Agent} turn without a known process expired, active={active.Count}");
            }
        }
        CheckLowBattery();
        RefreshState();
    }

    private void ReapplyPowerRequest()
    {
        request?.Dispose();
        request = null;
        RefreshState();
    }

    private void RefreshState()
    {
        bool working = active.Count > 0;
        TimeSpan remaining = finishedAt is long start ? grace - Stopwatch.GetElapsedTime(start) : TimeSpan.Zero;
        bool waiting = remaining > TimeSpan.Zero;
        bool pending = pendingClaude.Count > 0;
        // Scheduled or background work alone must not drain a low battery.
        bool wanted = working || ((waiting || pending) && !batteryLow);
        bool keepDisplay = display.Checked && (working || (waiting && !pending));
        if (wanted && (request is null || request.KeepDisplay != keepDisplay))
        {
            try
            {
                var next = new PowerRequest(keepDisplay);
                request?.Dispose();
                request = next;
                requestError = false;
                Log($"Power request held ({(keepDisplay ? "system + display" : "system")})");
            }
            catch (Win32Exception ex)
            {
                if (!requestError)
                    Log($"Power request failed (Win32 {ex.NativeErrorCode})");
                requestError = true;
            }
        }
        else if (!wanted && (request is not null || requestError))
        {
            request?.Dispose();
            request = null;
            requestError = false;
            Log("Power request released");
        }

        string state = working ? WorkingStatus()
            : pending ? PendingStatus(pendingClaude.Values)
            : waiting ? $"{text.Cooldown} ({remaining:mm\\:ss})"
            : text.SleepAllowed;
        if (requestError)
            state = working ? $"{state} | {text.PowerRequestError}" : text.PowerRequestError;
        if (stopping is not null)
            state = $"{text.LowBattery.Status} | {state}";
        status.Text = state;
        tray.Text = $"AgentAwake — {state}";
        tray.Icon = requestError ? errorIcon : working ? workingIcon : waiting ? waitingIcon : idleIcon;
        allowSleep.Enabled = wanted;
    }

    private string WorkingStatus()
    {
        var agents = active.Keys.GroupBy(key => key.Agent)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                string name = AgentName(group.Key);
                int count = group.Count();
                return count == 1 ? name : $"{name} ({count})";
            });
        return $"{text.Working} — {string.Join(" + ", agents)}";
    }

    private static string AgentName(string agent) => agent == "claude" ? "Claude Code" : "Codex";

    private void Log(string message)
    {
        try
        {
            lock (logLock)
                File.AppendAllText(logPath, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        // Application.Run disposes the context when the tray exits, and Main disposes it again.
        if (disposed)
            return;
        disposed = true;
        if (disposing)
        {
            shutdown.Cancel();
            team?.Shutdown();
            timer.Dispose();
            monitor.Dispose();
            request?.Dispose();
            foreach (var turn in active.Values)
                turn.Owner?.Dispose();
            ClearPendingClaudeWork();
            if (stopping is { } stop)
                EndStop(stop);
            tray.Dispose();
            idleIcon.Dispose();
            workingIcon.Dispose();
            waitingIcon.Dispose();
            errorIcon.Dispose();
            workingDot.Dispose();
            idleDot.Dispose();
            menu.Dispose();
            dispatch.Dispose();
            Log("Exited");
        }
        base.Dispose(disposing);
    }

    private sealed record ActiveTurn(string? Id, Process? Owner, DateTime Started);
}

internal sealed record HookSignal(string Agent, string Event, string Session, string? Turn, string? Subagent,
    string? Prompt = null, string? Transcript = null, ClaudePendingSnapshot? Pending = null, string? CancelledId = null)
{
    public bool IsValid => Agent is "codex" or "claude"
        && Session?.Length is > 0 and <= 128
        && (Turn is null || Turn.Length <= 128)
        && (Prompt is null || Prompt.Length <= 1000)
        && (Transcript is null || Transcript.Length <= 1024)
        && (Pending is null || Agent == "claude" && Event is ("Stop" or "SubagentStop") && Pending.IsValid)
        && (CancelledId is null || Agent == "claude" && Event is ("CronDelete" or "TaskStop") && CancelledId.Length is > 0 and <= 64)
        && (Event is "SubagentStart" or "SubagentStop"
            ? Agent == "claude" && Subagent?.Length is > 0 and <= 128
            : Subagent is null && (Event is "UserPromptSubmit" or "Stop" or "StopFailure" or "Interrupt" or "SessionEnd"
                || Agent == "claude" && CancelledId is not null && Event is ("CronDelete" or "TaskStop")));
}

internal sealed class PowerRequest : IDisposable
{
    private const int DisplayRequired = 0;
    private const int SystemRequired = 1;
    private readonly SafeFileHandle handle;
    public bool KeepDisplay { get; }

    public PowerRequest(bool keepDisplay)
    {
        var reason = Marshal.StringToHGlobalUni("AgentAwake: active agent work or cooldown");
        try
        {
            var context = new ReasonContext { Flags = 1, Reason = reason };
            handle = PowerCreateRequest(ref context);
            if (handle.IsInvalid || !PowerSetRequest(handle, SystemRequired)
                || (keepDisplay && !PowerSetRequest(handle, DisplayRequired)))
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            KeepDisplay = keepDisplay;
        }
        finally
        {
            Marshal.FreeHGlobal(reason);
        }
    }

    public void Dispose()
    {
        if (KeepDisplay)
            PowerClearRequest(handle, DisplayRequired);
        PowerClearRequest(handle, SystemRequired);
        handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public IntPtr Reason;
        // The union also holds the larger detailed-reason variant.
        private uint reasonId;
        private uint stringCount;
        private IntPtr reasonStrings;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle handle, int requestType);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle handle, int requestType);
}

internal sealed class DisplayMonitor : NativeWindow, IDisposable
{
    private static readonly Guid DisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    private readonly Action<string> log;
    private readonly Action resume;
    private readonly IntPtr registration;

    public DisplayMonitor(Action<string> log, Action resume)
    {
        this.log = log;
        this.resume = resume;
        CreateHandle(new CreateParams());
        var guid = DisplayState;
        registration = RegisterPowerSettingNotification(Handle, ref guid, 0);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0218)
        {
            if (message.WParam == 0x8013 && message.LParam != IntPtr.Zero
                && Marshal.PtrToStructure<Guid>(message.LParam) == DisplayState
                && Marshal.ReadInt32(message.LParam, 16) == 4)
            {
                int state = Marshal.ReadInt32(message.LParam, 20);
                log($"Display {(state == 0 ? "off" : state == 1 ? "on" : "dimmed")}");
            }
            else if (message.WParam == 4)
                log("System suspend");
            else if (message.WParam == 18)
            {
                log("System resume");
                resume();
            }
        }
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (registration != IntPtr.Zero)
            UnregisterPowerSettingNotification(registration);
        DestroyHandle();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr receiver, ref Guid setting, int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr registration);
}

internal static class ProcessAncestry
{
    public static Process? FindAgent(NamedPipeServerStream pipe, string agent)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid))
            return null;
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid)
            return null;

        var entries = new Dictionary<uint, (uint Parent, string Executable)>();
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (Process32First(snapshot, ref entry))
        {
            do
            {
                entries[entry.Pid] = (entry.Parent, entry.Executable);
            } while (Process32Next(snapshot, ref entry));
        }

        for (int depth = 0; depth < 12 && entries.TryGetValue(pid, out var process); depth++)
        {
            if (process.Executable.Equals($"{agent}.exe", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var owner = Process.GetProcessById((int)pid);
                    // Open the process while the shell is still reporting the hook.
                    try
                    {
                        _ = owner.Handle;
                        return owner;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        owner.Dispose();
                        return null;
                    }
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }
            pid = process.Parent;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint Pid;
        public IntPtr DefaultHeap;
        public uint Module;
        public uint Threads;
        public uint Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Executable;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
}
