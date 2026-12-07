using System.Media;

/// <summary>Edits the low-battery settings. DialogResult.OK saves them; DialogResult.Yes starts a test with them.</summary>
internal sealed class LowBatterySettingsForm : Form
{
    private readonly CheckBox enabled;
    private readonly NumericUpDown percent;
    private readonly NumericUpDown wait;
    private readonly RadioButton hibernate;
    private readonly RadioButton sleep;

    public LowBatterySettingsForm(LowBatteryText text, LowBatterySettings current, PowerCapabilities power, BatteryStatus battery)
    {
        Text = text.Title;
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        enabled = new CheckBox { Text = text.Enable, Checked = current.Enabled, AutoSize = true, Margin = new Padding(0, 0, 0, 10) };
        percent = Number(LowBatterySettings.MinPercent, LowBatterySettings.MaxPercent, current.Percent);
        wait = Number(LowBatterySettings.MinWaitMinutes, LowBatterySettings.MaxWaitMinutes, current.WaitMinutes);
        hibernate = Choice(text.Hibernate, power.CanHibernate, text.NotAvailable);
        sleep = Choice(text.Sleep, power.CanSleep, text.NotAvailable);
        (current.Action == SuspendAction.Hibernate && power.CanHibernate || !power.CanSleep ? hibernate : sleep).Checked = true;

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Margin = new Padding(18, 0, 0, 6) };
        grid.Controls.Add(Caption(text.Percent), 0, 0);
        grid.Controls.Add(percent, 1, 0);
        grid.Controls.Add(Caption("%"), 2, 0);
        grid.Controls.Add(Caption(text.Wait), 0, 1);
        grid.Controls.Add(wait, 1, 1);
        grid.Controls.Add(Caption(text.MinutesUnit), 2, 1);
        var then = Caption(text.Then);
        then.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        grid.Controls.Add(then, 0, 2);
        var actions = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = Padding.Empty };
        actions.Controls.AddRange([hibernate, sleep]);
        grid.Controls.Add(actions, 1, 2);
        grid.SetColumnSpan(actions, 2);

        string now = !battery.HasBattery ? text.NoBattery
            : string.Format(text.BatteryNow, battery.Percent?.ToString() ?? "?", battery.OnBattery ? text.OnBattery : text.PluggedIn);
        var state = Paragraph(now, 440);
        state.Margin = new Padding(0, 4, 0, 6);
        var help = Paragraph(text.Help, 440);
        help.ForeColor = SystemColors.GrayText;

        var test = new Button { Text = text.Test, AutoSize = true, DialogResult = DialogResult.Yes };
        new ToolTip().SetToolTip(test, text.TestTip);
        var save = new Button { Text = text.Save, AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = text.Cancel, AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new TableLayoutPanel { AutoSize = true, ColumnCount = 4, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttons.Controls.Add(test, 0, 0);
        buttons.Controls.Add(save, 2, 0);
        buttons.Controls.Add(cancel, 3, 0);

        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1 };
        layout.Controls.AddRange([enabled, grid, state, help, buttons]);
        Controls.Add(layout);
        AcceptButton = save;
        CancelButton = cancel;
    }

    public LowBatterySettings Result => new(enabled.Checked, (int)percent.Value, (int)wait.Value,
        hibernate.Checked ? SuspendAction.Hibernate : SuspendAction.Sleep);

    private static NumericUpDown Number(int minimum, int maximum, int value) => new()
    {
        Minimum = minimum,
        Maximum = maximum,
        Value = Math.Clamp(value, minimum, maximum),
        Width = 64,
        TextAlign = HorizontalAlignment.Right
    };

    private static RadioButton Choice(string label, bool available, string notAvailable) => new()
    {
        Text = available ? label : $"{label} {notAvailable}",
        Enabled = available,
        AutoSize = true
    };

    private static Label Caption(string value) => new()
    {
        Text = value,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 6, 6, 6)
    };

    internal static Label Paragraph(string value, int width) => new()
    {
        Text = value,
        AutoSize = true,
        MaximumSize = new Size(width, 0)
    };
}

/// <summary>Tells the user that the agents are being stopped and when the computer will be suspended.</summary>
internal sealed class LowBatteryWarningForm : Form
{
    private readonly Label battery;
    private readonly Label agents;
    private readonly Label countdown;

    public event EventHandler? SuspendNow;
    public event EventHandler? CancelStop;

    public LowBatteryWarningForm(LowBatteryText text, SuspendAction action, bool test)
    {
        Text = test ? text.WarningTestTitle : text.WarningTitle;
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        TopMost = true;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        // A fixed width keeps the window from jumping and cutting its title as the text changes.
        battery = LowBatterySettingsForm.Paragraph("", 380);
        battery.MinimumSize = new Size(380, 0);
        agents = LowBatterySettingsForm.Paragraph("", 380);
        agents.Margin = new Padding(0, 6, 0, 6);
        countdown = LowBatterySettingsForm.Paragraph("", 380);
        countdown.Font = new Font(Font, FontStyle.Bold);

        var now = new Button { Text = string.Format(text.Now, text.Action(action)), AutoSize = true };
        now.Click += (_, _) => SuspendNow?.Invoke(this, EventArgs.Empty);
        var cancel = new Button { Text = text.Cancel, AutoSize = true };
        cancel.Click += (_, _) => CancelStop?.Invoke(this, EventArgs.Empty);
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 12, 0, 0)
        };
        buttons.Controls.AddRange([cancel, now]);

        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1 };
        layout.Controls.AddRange([battery, agents, countdown, buttons]);
        Controls.Add(layout);
        CancelButton = cancel;

        // Closing the window is the same as Cancel. The window stays until the tray ends the stop
        // and closes it, so the tray never disposes it from inside its own closing event.
        FormClosing += (_, e) =>
        {
            if (closingByTray || e.CloseReason != CloseReason.UserClosing)
                return;
            e.Cancel = true;
            BeginInvoke(() => CancelStop?.Invoke(this, EventArgs.Empty));
        };
    }

    private bool closingByTray;

    public void CloseByTray()
    {
        closingByTray = true;
        Close();
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        var area = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(this);
        Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
        SystemSounds.Exclamation.Play();
    }

    public void Display(string batteryLine, string agentsLine, string countdownLine)
    {
        battery.Text = batteryLine;
        agents.Text = agentsLine;
        countdown.Text = countdownLine;
        if (!Visible)
            Show();
    }
}
