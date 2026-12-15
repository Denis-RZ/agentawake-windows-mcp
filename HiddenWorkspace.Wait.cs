using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

internal sealed partial class HiddenWorkspace
{
    private static readonly TimeSpan WaitPollInterval = TimeSpan.FromMilliseconds(100);
    private readonly HashSet<string> observedWindows = new(StringComparer.OrdinalIgnoreCase);
    private Task<WaitObservation[]>? controlProbe;

    public WaitResult Wait(WaitCondition[] conditions, TimeSpan timeout)
    {
        if (conditions.Any(condition => condition.Window is { } id && !observedWindows.Contains(id)))
            throw new ArgumentException("Use window IDs previously returned in this workspace.");

        var watch = Stopwatch.StartNew();
        var observations = conditions.Select(condition => new WaitObservation(condition, false, "not_checked")).ToArray();
        do
        {
            var windows = Windows();
            var controls = new List<(int Index, WorkspaceWindow Window)>();
            for (int i = 0; i < conditions.Length; i++)
            {
                var condition = conditions[i];
                observations[i] = ReadWindowState(condition, windows, observations[i]);
                if (condition.Kind == "control" && observations[i].Window is { } window)
                    controls.Add((i, window));
            }

            if (controls.Count > 0)
            {
                if (controlProbe is { IsCompleted: false })
                {
                    // A provider from an earlier wait may still be blocked. Limit
                    // each workspace to a single outstanding UI Automation probe.
                    foreach (var (index, window) in controls)
                        observations[index] = new(conditions[index], false, "probe_busy", window);
                }
                else if (watch.Elapsed < timeout)
                {
                    var requests = controls.Select(control => (conditions[control.Index], control.Window)).ToArray();
                    controlProbe = StartControlProbe(requests);
                    try
                    {
                        var remaining = timeout - watch.Elapsed;
                        if (remaining <= TimeSpan.Zero)
                            break;
                        var readings = controlProbe.WaitAsync(remaining).GetAwaiter().GetResult();
                        for (int i = 0; i < controls.Count; i++)
                            observations[controls[i].Index] = readings[i];
                    }
                    catch (TimeoutException)
                    {
                        break;
                    }
                }
            }

            if (observations.All(observation => observation.Matched))
            {
                // A UI Automation read can take time. Check the window conditions
                // again before accepting the combination as matched.
                if (controls.Count > 0)
                {
                    windows = Windows();
                    for (int i = 0; i < conditions.Length; i++)
                        observations[i] = ReadWindowState(conditions[i], windows, observations[i]);
                }
                if (observations.All(observation => observation.Matched))
                    return new("matched", watch.ElapsedMilliseconds, observations);
            }

            var delay = timeout - watch.Elapsed;
            if (delay > TimeSpan.Zero)
                Thread.Sleep(delay < WaitPollInterval ? delay : WaitPollInterval);
        } while (watch.Elapsed < timeout);

        return new("timed_out", watch.ElapsedMilliseconds, observations);
    }

    private static WaitObservation ReadWindowState(WaitCondition condition, IReadOnlyList<WorkspaceWindow> windows,
        WaitObservation previous)
    {
        var window = condition.Kind == "window_open"
            ? windows.FirstOrDefault(item => item.Title == condition.Title)
            : windows.FirstOrDefault(item => item.Id.Equals(condition.Window, StringComparison.OrdinalIgnoreCase));
        return condition.Kind switch
        {
            "window_open" when window is not null => new(condition, true, "window_open", window),
            "window_open" => new(condition, false, "window_not_found"),
            "window_closed" when window is null => new(condition, true, "window_closed"),
            "window_closed" => new(condition, false, "window_still_open", window),
            _ when window is null => new(condition, false, "window_not_found"),
            _ when window.Id == previous.Window?.Id => previous with { Window = window },
            _ => new(condition, false, "not_checked", window)
        };
    }

    private Task<WaitObservation[]> StartControlProbe((WaitCondition Condition, WorkspaceWindow Window)[] requests)
    {
        var workspaceJob = job;
        return RunOnDesktop(() =>
            requests.Select(request => ReadControl(request.Condition, request.Window, workspaceJob)).ToArray());
    }

    private static WaitObservation ReadControl(WaitCondition condition, WorkspaceWindow window, SafeFileHandle workspaceJob)
    {
        try
        {
            var handle = nint.Parse(window.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (Native.GetWindowThreadProcessId(handle, out uint pid) == 0 || !OwnsProcess(pid, workspaceJob))
                return new(condition, false, "window_not_found");

            var root = AutomationElement.FromHandle(handle);
            var candidates = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, condition.Name));
            var values = new List<string?>();
            bool matched = false;
            foreach (AutomationElement candidate in candidates)
            {
                try
                {
                    var properties = candidate.Current;
                    if (properties.Name != condition.Name || properties.IsOffscreen
                        || !OwnsProcess((uint)properties.ProcessId, workspaceJob))
                        continue;

                    if (condition.Value is null)
                        return new(condition, true, "control_matched", window);

                    string? value = !properties.IsPassword && candidate.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                        ? ((ValuePattern)pattern).Current.Value : null;
                    if (values.Count < 4)
                        values.Add(value);
                    if (value == condition.Value)
                    {
                        matched = true;
                        // Include the matched value even when more than four controls share this name.
                        if (!values.Contains(value))
                            values[^1] = value;
                        break;
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // A control may disappear while the app updates its UI.
                }
            }

            string state = matched ? "control_matched" : values.Count == 0 ? "control_not_found" : "value_mismatch";
            return new(condition, matched, state, window, values.ToArray());
        }
        catch (Exception error) when (error is ElementNotAvailableException or COMException or Win32Exception
            or InvalidOperationException)
        {
            return new(condition, false, "probe_unavailable", window);
        }
    }

    public sealed record WaitCondition(string Kind, string? Window = null, string? Title = null,
        string? Name = null, string? Value = null);
    public sealed record WaitObservation(WaitCondition Condition, bool Matched, string State,
        WorkspaceWindow? Window = null, string?[]? ObservedValues = null);
    public sealed record WaitResult(string Status, long ElapsedMs, WaitObservation[] Conditions);
}
