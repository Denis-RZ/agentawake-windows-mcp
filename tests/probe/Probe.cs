// A small app for run.py. It uses plain C# 5 so that the .NET Framework compiler in Windows can build it too.
using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

static class Probe
{
    [STAThread]
    static void Main()
    {
#if NET
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); // The .NET Framework build is not DPI aware.
#endif
        Application.EnableVisualStyles();
        var form = new Form { Text = "Probe", ClientSize = new Size(800, 400) };
        var input = new TextBox { Left = 20, Top = 30, Width = 200, AccessibleName = "Input" };
        var result = new TextBox { Left = 20, Top = 110, Width = 300, ReadOnly = true, AccessibleName = "Result" };
        Action<string> report = text => result.Text = text;
        Action<string> dialog = title =>
        {
            using (var child = new Form { Text = title, ClientSize = new Size(200, 80) })
            {
                child.Controls.Add(new Button { Text = "OK", Left = 20, Top = 20, DialogResult = DialogResult.OK });
                child.ShowDialog(form);
            }
            report(title + " closed");
        };

        int saves = 0;
        var save = new Button { Left = 20, Top = 60, Text = "Save" };
        save.Click += (s, e) => report("Saved " + ++saves + " " + input.Text);
        var modal = new Button { Left = 140, Top = 60, Text = "Modal" };
        modal.Click += (s, e) => dialog("Button dialog");
        var disabled = new Button { Left = 260, Top = 60, Text = "Disabled", Enabled = false };
        var hang = new Button { Left = 200, Top = 260, Text = "Hang" };
        hang.Click += (s, e) => Thread.Sleep(30000);

        var check = new CheckBox { Left = 20, Top = 150, Text = "Check" };
        check.CheckedChanged += (s, e) => report("Check " + check.Checked);
        var first = new RadioButton { Left = 20, Top = 180, Text = "First", Checked = true };
        var second = new RadioButton { Left = 140, Top = 180, Text = "Second" };
        second.CheckedChanged += (s, e) => report("Second " + second.Checked);
        var list = new ListBox { Left = 20, Top = 210, Width = 120, Height = 60, AccessibleName = "List" };
        list.Items.AddRange(new object[] { "one", "two" });
        list.SelectedIndexChanged += (s, e) => report("List " + list.Text);
        var combo = new ComboBox { Left = 200, Top = 150, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Combo" };
        combo.Items.AddRange(new object[] { "red", "green" });
        combo.SelectedIndexChanged += (s, e) => report("Combo " + combo.Text);
        var link = new LinkLabel { Left = 200, Top = 220, Text = "Link" };
        link.LinkClicked += (s, e) => report("Link");
        var tree = new TreeView { Left = 340, Top = 200, Width = 180, Height = 70 };
        tree.Nodes.Add("node 1");
        tree.Nodes.Add("node 2");
        tree.AfterSelect += (s, e) => report("Tree " + e.Node.Text);

        var tools = new ToolStrip { Dock = DockStyle.Bottom };
        tools.Items.Add("Tool", null, (s, e) => report("Tool"));
        tools.Items.Add("Tool modal", null, (s, e) => dialog("Tool dialog"));
        var menu = new MenuStrip();
        menu.Items.Add("Refresh", null, (s, e) => report("Refresh"));

        // Each of these lies over, or extends past its container onto, a button that must not be clicked.
        var file = new ToolStripMenuItem("File") { Alignment = ToolStripItemAlignment.Right };
        file.DropDownItems.Add("Open", null, (s, e) => report("Open"));
        menu.Items.Add(file);
        var palette = new Button { Left = 340, Top = 60, Text = "Palette" };
        palette.Click += (s, e) =>
        {
            var child = new Form { Text = "Palette window", ClientSize = new Size(150, 60), ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual, Location = form.PointToScreen(new Point(570, 30)) };
            var strip = new ToolStrip();
            strip.Items.Add("Pen", null, (a, b) => { report("Pen"); child.Close(); });
            child.Controls.Add(strip);
            child.Show(form);
        };
        Action<int, int> danger = (top, height) =>
        {
            var button = new Button { Left = 560, Top = top, Width = 235, Height = height, Text = "Danger" };
            button.Click += (s, e) => report("DANGER");
            form.Controls.Add(button);
        };
        danger(26, 84);
        var panel = new Panel { Left = 560, Top = 120, Width = 200, Height = 40 };
        var clipped = new LinkLabel { Left = 0, Top = 30, Width = 150, Height = 40, Text = "Clipped link" };
        clipped.LinkClicked += (s, e) => report("Clipped link");
        panel.Controls.Add(clipped);
        danger(160, 40);
        var rows = new ListBox { Left = 560, Top = 210, Width = 120, Height = 45, IntegralHeight = false, ItemHeight = 30,
            DrawMode = DrawMode.OwnerDrawFixed, AccessibleName = "Rows" };
        for (int i = 0; i < 40; i++)
            rows.Items.Add("row " + i);
        rows.SelectedIndexChanged += (s, e) => report("Rows " + rows.Text);
        danger(255, 40);
        var marks = new CheckedListBox { Left = 560, Top = 310, Width = 120, Height = 50, CheckOnClick = true, AccessibleName = "Marks" };
        marks.Items.AddRange(new object[] { "mark 1", "mark 2" });
        marks.ItemCheck += (s, e) => report("Marked " + e.Index);
        var number = new NumericUpDown { Left = 340, Top = 290, Width = 80, AccessibleName = "Number" };
        number.ValueChanged += (s, e) => report("Number " + number.Value);
        // Keyboard: shortcuts, a mnemonic, a multi-line box and a password box.
        var export = new ToolStripMenuItem("Export", null, (s, e) => report("Export")) { ShortcutKeys = Keys.Control | Keys.Shift | Keys.E };
        file.DropDownItems.Add(export);
        form.KeyPreview = true;
        form.KeyDown += (s, e) => { if (e.KeyCode == Keys.F5 || e.KeyCode == Keys.F10) report("Key " + e.KeyData); };
        form.FormClosing += (s, e) => { e.Cancel = true; report("Closing"); };
        var mnemonic = new Button { Left = 440, Top = 290, Text = "&Quick" };
        mnemonic.Click += (s, e) => report("Quick");
        var notes = new TextBox { Left = 20, Top = 300, Width = 160, Height = 60, Multiline = true, AccessibleName = "Notes" };
        var secret = new TextBox { Left = 200, Top = 330, Width = 120, UseSystemPasswordChar = true, AccessibleName = "Secret" };
        secret.TextChanged += (s, e) => report("Secret length " + secret.TextLength);
        // The focus moves while text is typed: to the next box of a code, or to a dialog.
        var codeA = new TextBox { Left = 340, Top = 330, Width = 40, MaxLength = 2, AccessibleName = "Code A" };
        var codeB = new TextBox { Left = 390, Top = 330, Width = 40, MaxLength = 2, AccessibleName = "Code B" };
        codeA.TextChanged += (s, e) => { if (codeA.TextLength == 2) codeB.Focus(); };
        var ask = new TextBox { Left = 440, Top = 330, Width = 50, AccessibleName = "Ask" };
        ask.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) dialog("Enter dialog"); };
        ask.Validating += (s, e) => { if (ask.Text == "bad") { ask.Text = ""; dialog("Leave dialog"); } };
        form.Controls.AddRange(new Control[] { mnemonic, notes, secret, codeA, codeB, ask });

        form.Controls.AddRange(new Control[] { palette, panel, rows, marks, number });

        form.Controls.AddRange(new Control[] { input, save, modal, disabled, result, check, first, second, list,
            combo, hang, link, tree, tools, menu });
        Application.Run(form);
    }
}
