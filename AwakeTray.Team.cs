using static TeamText;
using System.IO;

internal sealed partial class AwakeTray
{
    readonly ToolStripMenuItem teamMenu=new(T("Teamwork…"));
    TeamWindow? team;

    void StartTeam()
    {
        teamMenu.Click+=(_,_)=>ShowTeam();
        tray.DoubleClick+=(_,_)=>ShowTeam();
        tray.BalloonTipClicked+=(_,_)=>{if(team?.NeedsAttention==true)ShowTeam();};
        ConnectTeam();
    }

    void ShowTeam()
    {
        if(team==null)ConnectTeam();
        if(team!=null)team.Present();
        else MessageBox.Show(T("Could not open the task. Check the AgentAwake log."),"AgentAwake");
    }

    void ConnectTeam()
    {
        try
        {
            team=new TeamWindow(new TeamStore(TeamStore.DefaultRoot));
            team.Attach((state,agent)=>{
                teamMenu.Text=state=="Needs an answer" ? T("Answer {0}…",agent) : T("Teamwork…");
                string? message=state switch {
                    "Needs an answer"=>T("{0} is waiting for your decision. Open Questions in AgentAwake.",agent),
                    "Started"=>T("{0} started a task that was handed to it. You can stop it in the Teamwork window.",agent),
                    "Accepted"=>T("The review is finished. The result is on the Conversation tab."),
                    "Waiting for limit"=>T("The work is waiting for a usage limit to reset. See the event log."),
                    "Paused" or "Needs a decision" or "Run cap reached"=>T("The work is paused. Open Teamwork to continue."),
                    _=>null
                };
                if(message!=null)
                {
                    Log("Team · "+agent+" · "+state);
                    tray.ShowBalloonTip(6000,"AgentAwake · "+T("Teamwork"),message,ToolTipIcon.Info);
                }
            });
        }
        catch(Exception e)
        {
            Log($"Team startup failed: {e.GetType().Name}");
            team?.Shutdown();
            team=null;
        }
    }
}
