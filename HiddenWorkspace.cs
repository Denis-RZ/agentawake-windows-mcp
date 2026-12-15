using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

internal sealed partial class HiddenWorkspace : IDisposable
{
    internal const string DesktopPrefix = "AgentAwake-UI-";
    private const uint DesktopAccess = 0x00C3; // Read, create, enumerate and write desktop objects.
    private const uint OwnerWindow = 4; // GW_OWNER
    private const uint MouseMove = 0x0200, LeftButtonDown = 0x0201, LeftButtonUp = 0x0202, MouseWheel = 0x020A;
    private const uint KeyDown = 0x0100, KeyUp = 0x0101;
    private const uint LeftButtonHeld = 1;
    private const uint ButtonClick = 0x00F5; // BM_CLICK
    private const int HotKeyAlreadyRegistered = 1409;
    private const uint ParentWindow = 1, RootWindow = 2; // GA_PARENT, GA_ROOT
    private const int WheelDelta = 120;
    private static readonly TimeSpan InspectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(10);
    private const uint CreateSuspendedWithoutConsole = 0x08000004;
    private SafeFileHandle job;
    private readonly IntPtr originalDesktop;
    private readonly IntPtr desktop;
    private readonly string name;
    private IntPtr inspectedWindow;
    private AutomationElement[] inspection = [];
    private int pageOffset;
    private AutomationElement[] inspectedElements = [];

    public HiddenWorkspace(string agent)
    {
        name = $"{DesktopPrefix}{agent}-{Guid.NewGuid():N}";
        originalDesktop = Native.GetThreadDesktop(Native.GetCurrentThreadId());
        job = CreateJob();
        try
        {
            desktop = Native.CreateDesktop(name, null, IntPtr.Zero, 0, DesktopAccess, IntPtr.Zero);
            if (desktop == IntPtr.Zero)
                throw Error();
            if (!Native.SetThreadDesktop(desktop))
            {
                var error = Error();
                Native.CloseDesktop(desktop);
                throw error;
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    private static SafeFileHandle CreateJob()
    {
        // Closing the last job handle stops the apps and any child processes they launched.
        var handle = Native.CreateJobObject(IntPtr.Zero, null);
        var limits = new Native.JobLimits { Basic = new Native.BasicLimits { Flags = 0x2000 } };
        if (!handle.IsInvalid
            && Native.SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<Native.JobLimits>()))
            return handle;
        var error = Error();
        handle.Dispose();
        throw error;
    }

    public uint Launch(string executable, IReadOnlyList<string> arguments)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)
            || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use the absolute path to an existing Windows .exe.");
        if (arguments.Any(argument => argument.Contains('\0')))
            throw new ArgumentException("Executable arguments cannot contain null characters.");
        executable = Path.GetFullPath(executable);
        var startup = new Native.StartupInfo
        {
            Size = Marshal.SizeOf<Native.StartupInfo>(),
            Desktop = $@"WinSta0\{name}"
        };
        var commandLine = new StringBuilder(string.Join(' ', arguments.Prepend(executable).Select(QuoteArgument)));
        if (!Native.CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateSuspendedWithoutConsole, IntPtr.Zero, Path.GetDirectoryName(executable), ref startup, out var process))
            throw Error();

        using var handle = new SafeFileHandle(process.Process, ownsHandle: true);
        using var thread = new SafeFileHandle(process.Thread, ownsHandle: true);
        if (!Native.AssignProcessToJobObject(job, handle) || Native.ResumeThread(thread) == uint.MaxValue)
        {
            var error = Error();
            Native.TerminateProcess(handle, 1);
            throw error;
        }
        return process.Id;
    }

    private static string QuoteArgument(string argument)
    {
        var escaped = Regex.Replace(argument, @"(\\*)""", match =>
            new string('\\', match.Groups[1].Length * 2 + 1) + '"');
        return '"' + Regex.Replace(escaped, @"\\+$", match => match.Value + match.Value) + '"';
    }

    public IReadOnlyList<WorkspaceWindow> Windows()
    {
        var result = new List<WorkspaceWindow>();
        Native.EnumDesktopWindows(desktop, (handle, _) =>
        {
            if (!Native.IsWindowVisible(handle) || !OwnsWindow(handle))
                return true;
            var title = new StringBuilder(512);
            Native.GetWindowText(handle, title, title.Capacity);
            var owner = Native.GetWindow(handle, OwnerWindow);
            string? ownerId = owner != IntPtr.Zero && Native.IsWindowVisible(owner) && OwnsWindow(owner)
                ? owner.ToString("X") : null;
            string id = handle.ToString("X");
            observedWindows.Add(id);
            result.Add(new WorkspaceWindow(id, title.ToString(), ownerId));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public object Inspect(string windowId, int offset)
    {
        var window = ResolveWindow(windowId);
        if (offset < 0 || (offset > 0 && (inspectedWindow != window || offset >= inspection.Length)))
            throw new ArgumentException("Start at offset 0 and use nextOffset from desktop_inspect.");
        RequireResponse(window);
        var controls = inspection;
        if (offset == 0)
            ClearInspection();
        else
            inspectedElements = [];
        var page = RunLimited(() => ReadPage(window, offset, offset == 0 ? null : controls), InspectTimeout);
        inspectedWindow = window;
        inspection = page.Controls;
        pageOffset = offset;
        inspectedElements = page.Elements;
        return new { window = windowId, elements = page.Descriptions, nextOffset = page.NextOffset };
    }

    private (AutomationElement[] Controls, AutomationElement[] Elements, List<object> Descriptions, int? NextOffset)
        ReadPage(IntPtr window, int offset, AutomationElement[]? controls)
    {
        const int pageSize = 150;
        using var dpi = new WindowDpiScope(window);
        var root = AutomationElement.FromHandle(window);
        controls ??= root.FindAll(TreeScope.Descendants, Condition.TrueCondition)
            .Cast<AutomationElement>().ToArray();
        var elements = new List<AutomationElement>();
        var result = new List<object>();
        int index = offset;
        var hosts = new Dictionary<string, IntPtr>(); // Controls with the same parent are in the same window.
        for (; index < controls.Length && elements.Count < pageSize; index++)
        {
            var element = controls[index];
            try
            {
                var properties = element.Current;
                if (!OwnsProcess((uint)properties.ProcessId))
                    continue;
                var (visible, owner) = Locate(element, HostWindow(element, hosts));
                string type = properties.ControlType.ProgrammaticName.Replace("ControlType.", "");
                bool canInvoke = element.TryGetCurrentPattern(InvokePattern.Pattern, out _);
                bool canToggle = element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle);
                bool canSetValue = element.TryGetCurrentPattern(ValuePattern.Pattern, out var value)
                    && !((ValuePattern)value).Current.IsReadOnly && !properties.IsPassword;
                string? currentValue = ReadValue(element);
                bool canSelect = element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selectionItem);
                bool? isSelected = canSelect ? ((SelectionItemPattern)selectionItem).Current.IsSelected : null;
                string? expandState = element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expansion)
                    ? ((ExpandCollapsePattern)expansion).Current.ExpandCollapseState.ToString() : null;
                string[]? selectedItems = !properties.IsPassword
                    && element.TryGetCurrentPattern(SelectionPattern.Pattern, out var selection)
                    ? ((SelectionPattern)selection).Current.GetSelection()
                        .Where(item => OwnsProcess((uint)item.Current.ProcessId) && !item.Current.IsPassword)
                        .Select(item => item.Current.Name).ToArray()
                    : null;
                result.Add(new
                {
                    element = offset + elements.Count,
                    name = properties.Name,
                    type,
                    enabled = properties.IsEnabled || IsUsable(element),
                    bounds = owner == window ? ScreenshotBounds(window, visible) : null,
                    // Menus and child windows are listed under their owner, but have their own screenshot.
                    window = owner == window || owner == IntPtr.Zero ? null : owner.ToString("X"),
                    value = currentValue,
                    toggleState = canToggle ? ((TogglePattern)toggle).Current.ToggleState.ToString() : null,
                    canInvoke,
                    canToggle,
                    canSetValue,
                    canSelect,
                    isSelected,
                    selectedItems,
                    expandState
                });
                elements.Add(element);
            }
            catch (ElementNotAvailableException)
            {
                // A control may disappear while the app updates its window.
            }
        }
        return (controls, elements.ToArray(), result, index < controls.Length ? index : null);
    }

    /// <summary>Returns false if the app was still handling the action when the time limit passed.</summary>
    public bool Act(string windowId, int index, string action, string? text)
    {
        var window = ResolveInputWindow(windowId);
        var element = InspectedElement(window, index);
        RequireResponse(window);
        return RunAction(expired => Act(element, action, text, expired));
    }

    private AutomationElement InspectedElement(IntPtr window, int index)
    {
        if (inspectedWindow != window || index < pageOffset || index - pageOffset >= inspectedElements.Length)
            throw new ArgumentException("Inspect this window first to get current control IDs.");
        return inspectedElements[index - pageOffset];
    }

    /// <summary>
    /// Returns false if the app was still handling the action when the time limit passed. An action that
    /// reports progress gets more time for as long as it advances.
    /// </summary>
    private bool RunAction(Action<CancellationToken> action, Func<int>? progress = null)
    {
        using var limit = new CancellationTokenSource();
        var expired = limit.Token;
        bool completed = true;
        try
        {
            RunLimited(() =>
            {
                action(expired);
                return true;
            }, ActionTimeout, progress);
        }
        catch (TimeoutException)
        {
            // Stop a delayed action that has not reached the app yet, so that a retry cannot repeat it.
            limit.Cancel();
            completed = false;
        }
        ClearInspection();
        return completed;
    }

    private void Act(AutomationElement element, string action, string? text, CancellationToken expired)
    {
        if (!OwnsProcess((uint)element.Current.ProcessId))
            throw new InvalidOperationException("The control no longer belongs to this workspace.");
        if (!IsUsable(element))
            throw new InvalidOperationException("The control is disabled.");
        if (Locate(element, HostWindow(element)).Root is var root && root != IntPtr.Zero)
            RequireInput(root);

        Action run = action switch
        {
            "invoke" when element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)
                => ((InvokePattern)invoke).Invoke,
            "toggle" when element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)
                => ((TogglePattern)toggle).Toggle,
            "select" when element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection)
                => () => SelectItem((SelectionItemPattern)selection),
            "expand" when element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand)
                => ((ExpandCollapsePattern)expand).Expand,
            "collapse" when element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var collapse)
                => ((ExpandCollapsePattern)collapse).Collapse,
            "set_value" when text is not null && !element.Current.IsPassword
                && element.TryGetCurrentPattern(ValuePattern.Pattern, out var value)
                => () => ((ValuePattern)value).SetValue(text),
            _ => throw new ArgumentException(
                "This action is unavailable for the selected control. If it has bounds, use desktop_click at their center.")
        };
        if (action == "select" && IsSelected(element))
            return;

        if (action is not ("invoke" or "toggle" or "select") || !PostAction(element, action, expired))
        {
            expired.ThrowIfCancellationRequested();
            try
            {
                run();
            }
            catch (Win32Exception error) when (error.NativeErrorCode == HotKeyAlreadyRegistered
                && action is "invoke" or "toggle" or "select")
            {
                // UI Automation focuses classic controls through a temporary hot key, which
                // fails on a hidden desktop before the control receives the action.
                if (!(action == "select" && IsSelected(element)) && !ClickElement(element, expired))
                    throw;
            }
        }

        if (action == "select" && !WaitUntilSelected(element))
            throw new InvalidOperationException("The app did not select this item. Inspect the window to see what changed.");
    }

    /// <summary>
    /// Acts on classic and Windows Forms controls with window messages. Their UI Automation
    /// providers need the input focus, or block until a dialog opened by the click closes.
    /// </summary>
    private bool PostAction(AutomationElement element, string action, CancellationToken expired)
    {
        var properties = element.Current;
        // Screen readers' older interface, used by Windows Forms toolbars, reports no framework.
        if (properties.FrameworkId is not ("WinForm" or "Win32" or ""))
            return false;
        var handle = new IntPtr(properties.NativeWindowHandle);
        if (handle != IntPtr.Zero && properties.ClassName.Contains("BUTTON", StringComparison.OrdinalIgnoreCase))
        {
            expired.ThrowIfCancellationRequested();
            PostInput(handle, ButtonClick, 0, IntPtr.Zero);
            return true;
        }
        if (action == "select")
        {
            // Selecting in a classic list box changes the list without telling the app. A click does
            // both, but in a list with check boxes it can also change the check mark.
            var parent = TreeWalker.RawViewWalker.GetParent(element);
            if (parent?.Current.ClassName.Contains("LISTBOX", StringComparison.OrdinalIgnoreCase) != true
                || element.TryGetCurrentPattern(TogglePattern.Pattern, out _))
                return false;
            if (ClickElement(element, expired))
                return true;
            if (element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scroll))
                ((ScrollItemPattern)scroll).ScrollIntoView();
            if (ClickElement(element, expired))
                return true;
            throw new InvalidOperationException("The item is out of view. Scroll the list to it with desktop_scroll, then inspect again.");
        }
        return action == "invoke" && ClickElement(element, expired);
    }

    private static string? ReadValue(AutomationElement element)
    {
        var properties = element.Current;
        if (properties.IsPassword)
            return null;
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
            return ((ValuePattern)value).Current.Value;
        // A classic multi-line box has text, but no value.
        return properties.ClassName.Contains("EDIT", StringComparison.OrdinalIgnoreCase)
            && element.TryGetCurrentPattern(TextPattern.Pattern, out var text)
            ? ((TextPattern)text).DocumentRange.GetText(-1) : null;
    }

    private static bool IsSelected(AutomationElement element) =>
        ((SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;

    private static bool WaitUntilSelected(AutomationElement element)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (IsSelected(element))
                    return true;
            }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException)
            {
                return true; // The app replaced the item or closed its list in response.
            }
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>The arrows of a Windows Forms number box report that they are disabled even when they work.</summary>
    private static bool IsUsable(AutomationElement element)
    {
        var properties = element.Current;
        if (properties.IsEnabled || properties.ControlType != ControlType.Button || properties.FrameworkId != "WinForm")
            return properties.IsEnabled;
        var parent = TreeWalker.RawViewWalker.GetParent(element)?.Current;
        return parent?.ControlType == ControlType.Spinner && parent.Value.IsEnabled;
    }

    /// <summary>
    /// Finds the visible part of a control in screen coordinates and the top-level window it is in.
    /// Read the coordinates in the DPI context of that window: otherwise Windows scales some controls
    /// of an app that is not DPI aware, but not others.
    /// </summary>
    private static (Native.Rect? Visible, IntPtr Root) Locate(AutomationElement element, IntPtr host)
    {
        if (host == IntPtr.Zero)
            return (null, IntPtr.Zero);
        var root = Native.GetAncestor(host, RootWindow);
        using var dpi = new WindowDpiScope(root);
        var properties = element.Current;
        var bounds = properties.BoundingRectangle;
        if (properties.IsOffscreen || bounds.IsEmpty)
            return (null, root);

        var visible = new Native.Rect
        {
            Left = (int)bounds.Left, Top = (int)bounds.Top, Right = (int)bounds.Right, Bottom = (int)bounds.Bottom
        };
        // A control can extend past the panels around it, where the pointer would reach something else.
        for (var window = host; window != IntPtr.Zero; window = Native.GetAncestor(window, ParentWindow))
        {
            var corner = new Native.NativePoint();
            if (!Native.GetClientRect(window, out var client) || !Native.ClientToScreen(window, ref corner))
                return (null, root);
            visible.Left = Math.Max(visible.Left, corner.X);
            visible.Top = Math.Max(visible.Top, corner.Y);
            visible.Right = Math.Min(visible.Right, corner.X + client.Right);
            visible.Bottom = Math.Min(visible.Bottom, corner.Y + client.Bottom);
            if (window == root)
                break;
        }
        return visible.Right > visible.Left && visible.Bottom > visible.Top ? (visible, root) : (null, root);
    }

    private static IntPtr HostWindow(AutomationElement element, Dictionary<string, IntPtr>? known = null)
    {
        int handle = element.Current.NativeWindowHandle;
        if (handle != 0)
            return new IntPtr(handle);
        if (TreeWalker.RawViewWalker.GetParent(element) is not { } parent)
            return IntPtr.Zero;
        if (known is null)
            return HostWindow(parent);
        string id = string.Join('.', parent.GetRuntimeId());
        if (!known.TryGetValue(id, out var host))
            known[id] = host = HostWindow(parent, known);
        return host;
    }

    private static ElementBounds? ScreenshotBounds(IntPtr window, Native.Rect? visible)
    {
        using var dpi = new WindowDpiScope(window);
        return visible is { } area && Native.GetWindowRect(window, out var frame)
            ? new(area.Left - frame.Left, area.Top - frame.Top, area.Right - area.Left, area.Bottom - area.Top) : null;
    }

    /// <summary>Clicks the visible part of a control through its own window, whatever lies above it.</summary>
    private bool ClickElement(AutomationElement element, CancellationToken expired)
    {
        var (visible, root) = Locate(element, HostWindow(element));
        if (visible is not { } area)
            return false;
        using var dpi = new WindowDpiScope(root);
        var host = HostWindow(element);
        int width = area.Right - area.Left, height = area.Bottom - area.Top;
        // A link label can be much wider than its text, which starts at the left.
        int x = element.Current.ControlType == ControlType.Hyperlink ? Math.Min(width, height) / 2 : width / 2;
        var client = ToClientPoint(host, new Native.NativePoint { X = area.Left + x, Y = area.Top + height / 2 });
        expired.ThrowIfCancellationRequested();
        PostClick(host, client);
        return true;
    }

    private void SelectItem(SelectionItemPattern selection)
    {
        var container = selection.Current.SelectionContainer;
        if (container?.Current.ControlType == ControlType.List)
            container = TreeWalker.RawViewWalker.GetParent(container);

        // The WinForms drop-down restores its previous value on collapse. Close it
        // before selecting through the item's provider so the new value persists.
        if (container is not null && container.Current.ControlType == ControlType.ComboBox
            && container.Current.FrameworkId == "WinForm"
            && OwnsProcess((uint)container.Current.ProcessId)
            && container.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var pattern)
            && ((ExpandCollapsePattern)pattern).Current.ExpandCollapseState == ExpandCollapseState.Expanded)
        {
            ((ExpandCollapsePattern)pattern).Collapse();
        }

        selection.Select();
    }

    public void Click(string windowId, int x, int y)
    {
        var window = ResolveInputWindow(windowId);
        using var dpi = new WindowDpiScope(window);
        var (target, client) = FindPointerTarget(window, ScreenshotPoint(window, x, y));
        ClearInspection();
        PostClick(target, client);
    }

    private void PostClick(IntPtr target, Native.NativePoint client)
    {
        var position = PackPoint(client);
        PostInput(target, MouseMove, 0, position); // Links react only to a pointer that is already over them.
        PostInput(target, LeftButtonDown, LeftButtonHeld, position);
        PostInput(target, LeftButtonUp, 0, position);
    }

    public void Drag(string windowId, int fromX, int fromY, int toX, int toY)
    {
        const int steps = 8;
        var window = ResolveInputWindow(windowId);
        using var dpi = new WindowDpiScope(window);
        var (target, start) = FindPointerTarget(window, ScreenshotPoint(window, fromX, fromY));
        var endScreen = ScreenshotPoint(window, toX, toY);
        RequireClientPoint(window, ToClientPoint(window, endScreen));
        var end = ToClientPoint(target, endScreen);
        var endPosition = PackPoint(end);

        ClearInspection();
        PostInput(target, LeftButtonDown, LeftButtonHeld, PackPoint(start));
        try
        {
            // Keep sending to the starting control, just as a captured drag does.
            for (int step = 1; step <= steps; step++)
            {
                var point = new Native.NativePoint
                {
                    X = start.X + (end.X - start.X) * step / steps,
                    Y = start.Y + (end.Y - start.Y) * step / steps
                };
                PostInput(target, MouseMove, LeftButtonHeld, PackPoint(point));
            }
        }
        finally
        {
            if (OwnsWindow(target))
                PostInput(target, LeftButtonUp, 0, endPosition);
        }
    }

    public void Scroll(string windowId, int x, int y, int notches)
    {
        if (notches == 0 || notches is < -10 or > 10)
            throw new ArgumentException("Use between -10 and 10 nonzero wheel notches.");
        var window = ResolveInputWindow(windowId);
        using var dpi = new WindowDpiScope(window);
        var screen = ScreenshotPoint(window, x, y);
        var (target, _) = FindPointerTarget(window, screen);
        var position = PackPoint(screen); // Wheel messages use screen coordinates.
        uint delta = (uint)(ushort)(short)(Math.Sign(notches) * WheelDelta) << 16;
        ClearInspection();
        for (int step = 0; step < Math.Abs(notches); step++)
            PostInput(target, MouseWheel, delta, position);
    }

    private (IntPtr Target, Native.NativePoint Client) FindPointerTarget(IntPtr target, Native.NativePoint screen)
    {
        while (true)
        {
            var client = ToClientPoint(target, screen);
            RequireClientPoint(target, client);
            var child = ChildAt(target, screen);
            if (child == IntPtr.Zero)
                return (target, client);
            if (!OwnsWindow(child))
                throw new InvalidOperationException("The selected control is outside this workspace.");
            target = child;
        }
    }

    /// <summary>Finds the child that would receive the pointer, looking through group boxes as Windows does.</summary>
    private static IntPtr ChildAt(IntPtr parent, Native.NativePoint screen)
    {
        const uint firstChild = 5, nextSibling = 2, hitTest = 0x0084;
        const int extendedStyle = -20, transparentStyle = 0x20;
        for (var child = Native.GetWindow(parent, firstChild); child != IntPtr.Zero; child = Native.GetWindow(child, nextSibling))
        {
            if (!Native.IsWindowVisible(child) || !Native.IsWindowEnabled(child)
                || (Native.GetWindowLong(child, extendedStyle) & transparentStyle) != 0
                || !Native.GetWindowRect(child, out var frame)
                || screen.X < frame.Left || screen.X >= frame.Right || screen.Y < frame.Top || screen.Y >= frame.Bottom)
                continue;
            if (Native.SendMessageTimeout(child, hitTest, IntPtr.Zero, PackPoint(screen), 3, 1000, out var hit) == IntPtr.Zero
                || unchecked((int)hit.ToUInt64()) != -1) // HTTRANSPARENT
                return child;
        }
        return IntPtr.Zero;
    }

    private static Native.NativePoint ScreenshotPoint(IntPtr window, int x, int y)
    {
        if (!Native.GetWindowRect(window, out var frame))
            throw Error();
        if (x < 0 || y < 0 || x >= frame.Right - frame.Left || y >= frame.Bottom - frame.Top)
            throw new ArgumentException("The coordinates must be inside the captured window.");
        return new Native.NativePoint { X = frame.Left + x, Y = frame.Top + y };
    }

    private static Native.NativePoint ToClientPoint(IntPtr target, Native.NativePoint screen)
    {
        if (!Native.ScreenToClient(target, ref screen))
            throw new InvalidOperationException("Could not translate the pointer coordinates.");
        return screen;
    }

    private static void RequireClientPoint(IntPtr target, Native.NativePoint client)
    {
        if (!Native.GetClientRect(target, out var bounds)
            || client.X < 0 || client.Y < 0 || client.X >= bounds.Right || client.Y >= bounds.Bottom)
            throw new ArgumentException("Use coordinates within the window's client area.");
    }

    private static IntPtr PackPoint(Native.NativePoint point)
    {
        if (point.X is < short.MinValue or > short.MaxValue || point.Y is < short.MinValue or > short.MaxValue)
            throw new ArgumentException("The pointer coordinates exceed the Windows message range.");
        return new IntPtr((point.Y << 16) | (point.X & 0xffff));
    }

    private void PostInput(IntPtr target, uint message, uint state, IntPtr data)
    {
        if (!OwnsWindow(target))
            throw new InvalidOperationException("The selected control no longer belongs to this workspace.");
        if (!Native.PostMessage(target, message, new UIntPtr(state), data))
            throw Error();
    }

    public byte[] Screenshot(string windowId)
    {
        var window = ResolveWindow(windowId);
        using var dpi = new WindowDpiScope(window);
        if (!Native.GetWindowRect(window, out var rect))
            throw Error();
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0 || (long)width * height > 12_000_000)
            throw new InvalidOperationException("The window has no usable bounds for capture.");

        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            IntPtr dc = graphics.GetHdc();
            try
            {
                RequireResponse(window);
                if (!OwnsWindow(window) || !Native.PrintWindow(window, dc, 0) || !OwnsWindow(window))
                    throw new InvalidOperationException("The workspace window could not be captured.");
            }
            finally
            {
                graphics.ReleaseHdc(dc);
            }
        }
        using var image = new MemoryStream();
        bitmap.Save(image, ImageFormat.Png);
        return image.ToArray();
    }

    public void Reset()
    {
        var replacement = CreateJob();
        if (!Native.TerminateJobObject(job, 0))
        {
            var error = Error();
            replacement.Dispose();
            throw error;
        }
        job.Dispose();
        job = replacement;
        observedWindows.Clear();
        ClearInspection();
    }

    private void ClearInspection()
    {
        inspectedWindow = IntPtr.Zero;
        inspection = [];
        inspectedElements = [];
    }

    private IntPtr ResolveInputWindow(string id)
    {
        var window = ResolveWindow(id);
        RequireInput(window);
        return window;
    }

    private static void RequireInput(IntPtr window)
    {
        if (!Native.IsWindowEnabled(window))
            throw new InvalidOperationException("A dialog blocks this window. Find it with desktop_windows and close it first.");
    }

    private static void RequireResponse(IntPtr window)
    {
        if (Native.SendMessageTimeout(window, 0, IntPtr.Zero, IntPtr.Zero, 3, 3000, out _) == IntPtr.Zero)
            throw new InvalidOperationException("The application is not responding. Wait for it, or call desktop_reset.");
    }

    /// <summary>Runs a UI Automation call that the app may never answer, so the server itself cannot hang.</summary>
    private T RunLimited<T>(Func<T> call, TimeSpan timeout, Func<int>? progress = null)
    {
        var task = RunOnDesktop(call);
        long started = Stopwatch.GetTimestamp();
        for (int before = 0; ;)
        {
            try
            {
                return task.WaitAsync(timeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                if (progress?.Invoke() is not int now || now <= before || Stopwatch.GetElapsedTime(started) > TypingTimeout)
                    throw new TimeoutException("The application did not answer in time. Wait for it, or call desktop_reset.");
                before = now;
            }
        }
    }

    private Task<T> RunOnDesktop<T>(Func<T> call)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                var previous = Native.GetThreadDesktop(Native.GetCurrentThreadId());
                if (!Native.SetThreadDesktop(desktop))
                    throw Error();
                T result;
                try
                {
                    result = call();
                }
                finally
                {
                    Native.SetThreadDesktop(previous);
                }
                completion.SetResult(result);
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        return completion.Task;
    }

    private IntPtr ResolveWindow(string id)
    {
        if (!Windows().Any(window => window.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            || !nint.TryParse(id, System.Globalization.NumberStyles.HexNumber, null, out var handle)
            || !OwnsWindow(handle))
            throw new ArgumentException("Choose a window ID returned by desktop_windows in this workspace.");
        return handle;
    }

    private bool OwnsWindow(IntPtr handle)
    {
        Native.GetWindowThreadProcessId(handle, out uint pid);
        return OwnsProcess(pid);
    }

    private bool OwnsProcess(uint pid) => OwnsProcess(pid, job);

    private static bool OwnsProcess(uint pid, SafeFileHandle workspaceJob)
    {
        using var process = Native.OpenProcess(0x1000, false, pid);
        return !process.IsInvalid && Native.IsProcessInJob(process, workspaceJob, out bool belongs) && belongs;
    }

    public static int CountActiveDesktops()
    {
        int count = 0;
        Native.EnumDesktops(Native.GetProcessWindowStation(), (name, _) =>
        {
            if (name.StartsWith(DesktopPrefix, StringComparison.Ordinal))
                count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    public void Dispose()
    {
        job.Dispose();
        Native.SetThreadDesktop(originalDesktop);
        Native.CloseDesktop(desktop);
    }

    private static Win32Exception Error() => new(Marshal.GetLastWin32Error());

    public sealed record WorkspaceWindow(string Id, string Title, string? OwnerId);

    public sealed record ElementBounds(int X, int Y, int Width, int Height);

    private readonly struct WindowDpiScope(IntPtr window) : IDisposable
    {
        private readonly IntPtr previous = Native.SetThreadDpiAwarenessContext(
            Native.GetWindowDpiAwarenessContext(window));

        public void Dispose()
        {
            if (previous != IntPtr.Zero)
                Native.SetThreadDpiAwarenessContext(previous);
        }
    }

    private static class Native
    {
        public delegate bool WindowCallback(IntPtr window, IntPtr parameter);
        public delegate bool DesktopCallback([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr parameter);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct StartupInfo
        {
            public int Size;
            public string? Reserved, Desktop, Title;
            public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public ushort ShowWindow, Reserved2Size;
            public IntPtr Reserved2, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public uint Id, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct NativePoint { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BasicLimits
        {
            public long ProcessUserTime, JobUserTime;
            public uint Flags;
            public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JobLimits
        {
            public BasicLimits Basic;
            public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateDesktop(string name, string? device, IntPtr devmode, uint flags, uint access, IntPtr security);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("user32.dll")]
        public static extern IntPtr GetThreadDesktop(uint threadId);
        [DllImport("user32.dll")]
        public static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll")]
        public static extern IntPtr GetProcessWindowStation();
        [DllImport("user32.dll", EntryPoint = "EnumDesktopsW")]
        public static extern bool EnumDesktops(IntPtr station, DesktopCallback callback, IntPtr parameter);
        [DllImport("user32.dll")]
        public static extern bool EnumDesktopWindows(IntPtr desktop, WindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr window);
        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr window, StringBuilder title, int size);
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool AttachThreadInput(uint thread, uint target, bool attach);
        [DllImport("user32.dll")]
        public static extern IntPtr GetFocus();
        [DllImport("user32.dll")]
        public static extern IntPtr SetFocus(IntPtr window);
        [DllImport("user32.dll")]
        public static extern bool GetKeyboardState(byte[] keys);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetKeyboardState(byte[] keys);
        [DllImport("user32.dll")]
        public static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll")]
        public static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int ToUnicodeEx(uint code, uint scan, byte[] keys, [Out] char[] text, int size, uint flags, IntPtr layout);
        [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
        public static extern uint MapVirtualKey(uint code, uint mapType);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowRect(IntPtr window, out Rect rectangle);
        [DllImport("user32.dll")]
        public static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
        [DllImport("user32.dll")]
        public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr window, out Rect rectangle);
        [DllImport("user32.dll")]
        public static extern bool ScreenToClient(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        public static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        public static extern bool PostMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr window, IntPtr destination, uint flags);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        public static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
            uint flags, uint milliseconds, out UIntPtr result);
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processAttributes,
            IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? directory,
            ref StartupInfo startup, out ProcessInfo process);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(SafeFileHandle thread);
        [DllImport("kernel32.dll")]
        public static extern bool TerminateProcess(SafeFileHandle process, uint code);
        [DllImport("kernel32.dll")]
        public static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint process);
        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits info, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
        [DllImport("kernel32.dll")]
        public static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    }
}
