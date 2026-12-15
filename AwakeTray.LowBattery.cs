using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

/// <summary>
/// On a low battery, asks the working agents to stop through BatteryHook.cmd and suspends
/// the computer when they have stopped or the wait runs out.
/// </summary>
internal sealed partial class AwakeTray
{
    // After the last agent stops, the user still gets this long to cancel.
    private static readonly TimeSpan FinalNotice = TimeSpan.FromSeconds(30);
    private static readonly PowerCapabilities power = PowerCapabilities.Read();
    private LowBatterySettings lowBattery = LowBatterySettings.Default(power);
    private ToolStripMenuItem? lowBatteryItem;
    private LowBatteryStop? stopping;
    // False after the user cancelled a stop, until the charger is connected or the level rises above the threshold.
    private bool batteryArmed = true;
    private bool batteryLow;
    private static readonly TimeSpan SleepGap = TimeSpan.FromSeconds(30);

    private sealed class LowBatteryStop(bool test, SuspendAction action, TimeSpan wait, LowBatteryWarningForm warning)
    {
        public bool Test { get; } = test;
        public SuspendAction Action { get; } = action;
        public long Started { get; set; } = Stopwatch.GetTimestamp();
        public long Checked { get; set; } = Stopwatch.GetTimestamp();
        public TimeSpan Wait { get; } = wait;
        public LowBatteryWarningForm Warning { get; } = warning;
        public long? AllStopped { get; set; }
        public bool NoticeWritten { get; set; }
        public int? NoticePercent { get; set; }
    }

    private ToolStripMenuItem CreateLowBatteryItem()
    {
        try
        {
            BatteryNotice.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Stale battery notice could not be removed ({ex.GetType().Name})");
        }
        try
        {
            lowBattery = AgentSetup.ReadLowBattery(power);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"Low-battery settings could not be read ({ex.GetType().Name})");
        }
        lowBatteryItem = new ToolStripMenuItem(text.LowBattery.Menu);
        lowBatteryItem.Click += (_, _) => EditLowBattery();
        var battery = BatteryStatus.Read();
        Log($"Low-battery stop {(lowBattery.Enabled ? "on" : "off")} ({lowBattery.Percent}%, wait {lowBattery.WaitMinutes} min, " +
            $"{lowBattery.Action}; battery {(battery.HasBattery ? $"{battery.Percent}%" : "none")}, " +
            $"sleep {(power.CanSleep ? "yes" : "no")}, hibernate {(power.CanHibernate ? "yes" : "no")})");
        return lowBatteryItem;
    }

    private void EditLowBattery()
    {
        using var form = new LowBatterySettingsForm(text.LowBattery, lowBattery, power, BatteryStatus.Read());
        var result = form.ShowDialog();
        if (result == DialogResult.Yes)
        {
            if (stopping is null)
                StartStop(form.Result, test: true);
            return;
        }
        if (result != DialogResult.OK)
            return;
        try
        {
            AgentSetup.SaveLowBattery(form.Result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"Low-battery settings could not be saved ({ex.GetType().Name})");
            MessageBox.Show(text.LowBattery.SaveError, "AgentAwake", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        lowBattery = form.Result;
        batteryArmed = true;
        Log($"Low-battery stop {(lowBattery.Enabled ? "on" : "off")} ({lowBattery.Percent}%, wait {lowBattery.WaitMinutes} min, {lowBattery.Action})");
    }

    private void CheckLowBattery()
    {
        var battery = BatteryStatus.Read();
        if (stopping is { } stop)
        {
            AdvanceStop(stop, battery);
            return;
        }
        bool low = battery.OnBattery && battery.Percent is int level && level <= lowBattery.Percent;
        batteryLow = low && lowBattery.Enabled && batteryArmed;
        if (!low)
        {
            batteryArmed = true;
            return;
        }
        if (lowBattery.Enabled && batteryArmed && active.Count > 0)
            StartStop(lowBattery, test: false);
    }

    private void StartStop(LowBatterySettings settings, bool test)
    {
        var warning = new LowBatteryWarningForm(text.LowBattery, settings.Action, test);
        var stop = new LowBatteryStop(test, settings.Action, TimeSpan.FromMinutes(settings.WaitMinutes), warning);
        warning.SuspendNow += (_, _) => FinishStop(stop, reason: "suspend requested by the user");
        warning.CancelStop += (_, _) => CancelStop(stop, "cancelled by the user");
        stopping = stop;
        Log($"Low-battery stop started{(test ? " (test)" : "")}: {settings.Action}, wait {settings.WaitMinutes} min, active={active.Count}");
        AdvanceStop(stop, BatteryStatus.Read());
        RefreshState();
    }

    private void AdvanceStop(LowBatteryStop stop, BatteryStatus battery)
    {
        if (!stop.Test && battery.HasBattery && !battery.OnBattery)
        {
            CancelStop(stop, "charger connected");
            tray.ShowBalloonTip(0, "AgentAwake", text.LowBattery.CancelledCharger, ToolTipIcon.Info);
            return;
        }

        if (Stopwatch.GetElapsedTime(stop.Checked) > SleepGap)
        {
            // The computer slept through part of the countdown. Start it again, so that
            // waking the computer leaves time to cancel or to connect the charger.
            stop.Started = Stopwatch.GetTimestamp();
            stop.AllStopped = null;
            stop.NoticeWritten = false; // The notice names the deadline.
            Log("Low-battery countdown restarted after sleep");
        }
        stop.Checked = Stopwatch.GetTimestamp();

        TimeSpan elapsed = Stopwatch.GetElapsedTime(stop.Started);
        TimeSpan untilDeadline = stop.Wait - elapsed;
        if (!stop.NoticeWritten || stop.NoticePercent != battery.Percent)
            WriteNotice(stop, battery.Percent, DateTime.Now + untilDeadline);

        bool working = active.Count > 0;
        if (working)
            stop.AllStopped = null;
        else
            stop.AllStopped ??= Stopwatch.GetTimestamp();
        TimeSpan remaining = stop.AllStopped is long since
            ? Min(untilDeadline, FinalNotice - Stopwatch.GetElapsedTime(since))
            : untilDeadline;
        if (remaining <= TimeSpan.Zero)
        {
            FinishStop(stop, working ? "agents did not stop in time" : "agents stopped");
            return;
        }

        var lines = text.LowBattery;
        string action = lines.Action(stop.Action);
        string batteryLine = stop.Test ? lines.WarningTest
            : string.Format(lines.WarningBattery, battery.Percent?.ToString() ?? "?");
        string agentsLine = working ? string.Format(lines.WarningAgents, AgentList()) : lines.WarningNoAgents;
        string countdown = working
            ? string.Format(lines.WarningWaiting, action, Clock(remaining))
            : string.Format(lines.WarningFinal, action, Clock(remaining));
        stop.Warning.Display(batteryLine, agentsLine, countdown);
    }

    private void WriteNotice(LowBatteryStop stop, int? percent, DateTime deadline)
    {
        try
        {
            BatteryNotice.Write(percent, stop.Action, deadline, stop.Test);
            stop.NoticeWritten = true;
            stop.NoticePercent = percent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Battery notice could not be written ({ex.GetType().Name})");
        }
    }

    private void CancelStop(LowBatteryStop stop, string reason)
    {
        if (stopping != stop)
            return;
        EndStop(stop);
        if (!stop.Test)
            batteryArmed = false;
        Log($"Low-battery stop {reason}");
        RefreshState();
    }

    private void FinishStop(LowBatteryStop stop, string reason)
    {
        if (stopping != stop)
            return;
        EndStop(stop);
        string action = text.LowBattery.Action(stop.Action);
        Log($"Low-battery stop finished ({reason}), active={active.Count}");
        RefreshState();
        if (stop.Test)
        {
            Log($"Low-battery test: {stop.Action} skipped");
            tray.ShowBalloonTip(0, "AgentAwake", string.Format(text.LowBattery.TestFinished, action), ToolTipIcon.Info);
            return;
        }
        // Let the window close and the log reach the disk before Windows suspends.
        dispatch.BeginInvoke(() =>
        {
            Log($"Suspending: {stop.Action}");
            if (!PowerCapabilities.Suspend(stop.Action))
            {
                Log($"Suspend failed (Win32 {Marshal.GetLastWin32Error()})");
                tray.ShowBalloonTip(0, "AgentAwake", text.LowBattery.SuspendFailed, ToolTipIcon.Error);
            }
        });
    }

    private void EndStop(LowBatteryStop stop)
    {
        stopping = null;
        try
        {
            BatteryNotice.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Battery notice could not be removed ({ex.GetType().Name})");
        }
        stop.Warning.CloseByTray();
        stop.Warning.Dispose();
    }

    private string AgentList() => string.Join(", ", active.Keys.GroupBy(key => key.Agent)
        .OrderBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => group.Count() == 1 ? AgentName(group.Key) : $"{AgentName(group.Key)} ({group.Count()})"));

    private static string Clock(TimeSpan value)
    {
        int seconds = Math.Max(0, (int)Math.Ceiling(value.TotalSeconds));
        return $"{seconds / 60}:{seconds % 60:00}";
    }

    private static TimeSpan Min(TimeSpan first, TimeSpan second) => first < second ? first : second;
}
