using System.IO;

internal sealed partial class AwakeTray
{
    readonly ToolStripMenuItem teamMenu=new("Совместная работа…");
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
        else MessageBox.Show("Не удалось открыть задачу. Проверьте журнал AgentAwake.","AgentAwake");
    }

    void ConnectTeam()
    {
        try
        {
            team=new TeamWindow(new TeamStore(TeamStore.DefaultRoot));
            team.Attach((state,agent)=>{
                teamMenu.Text=state=="Нужен ответ" ? $"Нужен ответ · {agent}…" : "Совместная работа…";
                string? message=state switch {
                    "Нужен ответ"=>$"{agent} ждёт вашего решения. Откройте «Вопросы» в AgentAwake.",
                    "Передано"=>$"{agent} начал переданную ему задачу. Остановить её можно в окне «Совместная работа».",
                    "Принято"=>"Проверка закончена. Результат доступен во вкладке «Переписка».",
                    "Ждём лимит"=>"Работа ждёт восстановления лимита. Подробности в журнале.",
                    "Пауза" or "Нужен разбор" or "Предел запусков"=>"Работа приостановлена. Откройте «Совместная работа», чтобы продолжить.",
                    _=>null
                };
                if(message!=null)
                {
                    Log("Team · "+agent+" · "+state);
                    tray.ShowBalloonTip(6000,"AgentAwake · Совместная работа",message,ToolTipIcon.Info);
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
