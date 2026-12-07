using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

/// <summary>
/// Reminds the user to trust the battery hook in Codex. Codex skips a new or changed hook
/// until the user reviews it in /hooks, so without that step Codex would never hear about
/// a low battery.
/// </summary>
internal sealed partial class AwakeTray
{
    private ToolStripMenuItem? codexReview;
    private bool codexReminded;

    private ToolStripMenuItem CreateCodexReviewItem()
    {
        codexReview = new ToolStripMenuItem(text.LowBattery.CodexMenu) { Visible = false };
        codexReview.Click += (_, _) => ExplainCodexReview();
        return codexReview;
    }

    private void RefreshCodexReview()
    {
        if (codexReview is not null)
            codexReview.Visible = CodexReviewPending() == true;
    }

    /// <summary>Null when the Codex hook configuration cannot be read.</summary>
    private bool? CodexReviewPending()
    {
        try
        {
            return AgentSetup.CodexBatteryHookAwaitsTrust();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or System.Security.SecurityException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// At the end of a Codex turn the hook has had its chance to run, so a missing mark means
    /// Codex skipped it. The balloon appears once per tray start.
    /// </summary>
    private void RemindCodexReview(HookSignal signal)
    {
        if (codexReminded || signal.Agent != "codex" || signal.Event != "Stop" || CodexReviewPending() != true)
            return;
        codexReminded = true;
        tray.ShowBalloonTip(0, "AgentAwake", text.LowBattery.CodexBalloon, ToolTipIcon.Warning);
        Log("Codex battery hook review reminder shown");
    }

    private void ExplainCodexReview()
    {
        string message = text.LowBattery.CodexHelp;
        try
        {
            Clipboard.SetText("/hooks");
        }
        catch (ExternalException)
        {
            // Another application holds the clipboard. Drop the paragraph that says it was copied.
            message = message.Split("\n\n")[0];
        }
        MessageBox.Show(message, "AgentAwake", MessageBoxButtons.OK, MessageBoxIcon.Information);
        RefreshCodexReview();
    }
}
