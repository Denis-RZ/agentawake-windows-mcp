using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

internal enum SuspendAction
{
    Sleep,
    Hibernate
}

/// <summary>When and how AgentAwake stops agents and suspends the computer on a low battery.</summary>
internal sealed record LowBatterySettings(bool Enabled, int Percent, int WaitMinutes, SuspendAction Action)
{
    public const int MinPercent = 5;
    public const int MaxPercent = 50;
    public const int MinWaitMinutes = 1;
    public const int MaxWaitMinutes = 60;

    private const string EnabledKey = "lowBatteryStop";
    private const string PercentKey = "lowBatteryPercent";
    private const string WaitKey = "lowBatteryWaitMinutes";
    private const string ActionKey = "lowBatteryAction";

    public static LowBatterySettings Default(PowerCapabilities power) =>
        new(true, 15, 5, power.CanHibernate ? SuspendAction.Hibernate : SuspendAction.Sleep);

    public static LowBatterySettings Read(JsonObject settings, PowerCapabilities power)
    {
        var fallback = Default(power);
        bool enabled = settings[EnabledKey] is JsonValue on && on.TryGetValue(out bool value) ? value : fallback.Enabled;
        int percent = settings[PercentKey] is JsonValue p && p.TryGetValue(out int number)
            ? Math.Clamp(number, MinPercent, MaxPercent) : fallback.Percent;
        int wait = settings[WaitKey] is JsonValue w && w.TryGetValue(out int minutes)
            ? Math.Clamp(minutes, MinWaitMinutes, MaxWaitMinutes) : fallback.WaitMinutes;
        var action = settings[ActionKey] is JsonValue a && a.TryGetValue(out string? name)
            ? name switch
            {
                "sleep" => SuspendAction.Sleep,
                "hibernate" => SuspendAction.Hibernate,
                _ => fallback.Action
            }
            : fallback.Action;
        return new LowBatterySettings(enabled, percent, wait, power.Supports(action) ? action : fallback.Action);
    }

    public void Write(JsonObject settings)
    {
        settings[EnabledKey] = Enabled;
        settings[PercentKey] = Percent;
        settings[WaitKey] = WaitMinutes;
        settings[ActionKey] = Action == SuspendAction.Hibernate ? "hibernate" : "sleep";
    }
}

/// <summary>The battery state Windows reports.</summary>
internal readonly record struct BatteryStatus(bool HasBattery, bool OnBattery, int? Percent)
{
    public static BatteryStatus Read()
    {
        if (!GetSystemPowerStatus(out var status))
            return new BatteryStatus(false, false, null);
        // 128: no system battery; 255: unknown status.
        bool hasBattery = status.BatteryFlag is not (128 or 255);
        return new BatteryStatus(hasBattery, hasBattery && status.ACLineStatus == 0,
            status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}

/// <summary>Which ways of suspending the computer are available.</summary>
internal readonly record struct PowerCapabilities(bool CanSleep, bool CanHibernate)
{
    public bool Supports(SuspendAction action) => action == SuspendAction.Hibernate ? CanHibernate : CanSleep;

    public static PowerCapabilities Read()
    {
        var caps = new byte[256];
        if (!GetPwrCapabilities(caps))
            return new PowerCapabilities(true, false);
        // SYSTEM_POWER_CAPABILITIES is a run of BOOLEANs: SystemS1..S4 at offsets 3..6,
        // HiberFilePresent at 8 and AoAc (modern standby) at 20.
        bool sleep = caps[3] != 0 || caps[4] != 0 || caps[5] != 0 || caps[20] != 0;
        bool hibernate = caps[6] != 0 && caps[8] != 0;
        return new PowerCapabilities(sleep, hibernate);
    }

    /// <summary>Asks Windows to sleep or hibernate. Applications may not veto it.</summary>
    public static bool Suspend(SuspendAction action) =>
        SetSuspendState(action == SuspendAction.Hibernate, force: false, disableWakeEvent: false);

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetPwrCapabilities(byte[] capabilities);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);
}

/// <summary>
/// The file BatteryHook.cmd prints after every agent tool call. While it exists, Claude Code
/// and Codex receive its text as additional context and are asked to stop.
/// </summary>
internal static class BatteryNotice
{
    public static string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "battery-notice.json");

    public static void Write(int? percent, SuspendAction action, DateTime deadline, bool test)
    {
        string verb = action == SuspendAction.Hibernate ? "hibernate" : "go to sleep";
        string battery = !test && percent is int value ? $"is at {value}% and is not charging" : "is low";
        string message = test
            ? $"AgentAwake low-battery test: the user is checking the low-battery stop. This is a test and the computer will not {verb}, but behave as if it were real. "
            : "";
        message += $"AgentAwake: the laptop battery {battery}. The computer will {verb} as soon as every agent has stopped, " +
            $"and at {deadline:HH:mm} at the latest. Do not start new work. Finish or safely pause the current step, " +
            "write down anything needed to resume, briefly tell the user in their language that you stopped because the battery is low, " +
            "and end your turn now.";
        var json = new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PostToolUse",
                ["additionalContext"] = message
            }
        };
        // cmd's type command prints the bytes as they are, so keep the file ASCII.
        string text = json.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default });
        string stage = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(stage, text);
            File.Move(stage, Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(stage))
                File.Delete(stage);
        }
    }

    public static void Clear()
    {
        if (File.Exists(Path))
            File.Delete(Path);
    }
}
