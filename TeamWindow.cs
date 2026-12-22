using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.IO.Pipes;
using System.Text;

internal static class TeamEntry
{
    internal static string Pipe => "AgentAwakeTeam-" + System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    internal sealed record Submit(TeamRequest? Request,bool Start,string? TaskId=null,int Attempt=0,string? Answer=null);
    // Lets a chat sleep until its task needs attention. It reads only local files, so waiting costs
    // no tokens. `seen` is the attempt the chat has already been told about.
    internal static int Wait(TeamStore store,string id,int seen,Stream output,int interval=2000)
    {
        for(int missing=0;;Thread.Sleep(interval))
        {
            TeamTask? task=null;
            try{task=store.Load(id);}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){}
            if(task==null)
            {
                if(++missing>=5)return 1;
                continue;
            }
            missing=0;
            if(!task.Settled || !task.Finished && task.Attempt==seen)continue;
            using var writer=new StreamWriter(output,new UTF8Encoding(false),leaveOpen:true);
            writer.WriteLine(task.Summary());
            return 0;
        }
    }

    internal static int Run(string[] args,string? channel=null)
    {
        if(args is ["--team-worker"]) return TeamCli.Worker();
        if(args is ["--team-wait",var waited]) return Wait(new TeamStore(TeamStore.DefaultRoot),waited,-1,Console.OpenStandardOutput());
        if(args is ["--team-wait",var again,var seen] && int.TryParse(seen,out int known))
            return Wait(new TeamStore(TeamStore.DefaultRoot),again,known,Console.OpenStandardOutput());
        try
        {
            Submit input=new(null,false);
            if(args is ["--team-delegate",var repo,"Codex" or "Claude",var brief])
            {
                var delegated=TeamRequest.Delegate(Path.GetFullPath(repo),File.ReadAllText(brief).Trim(),args[2],
                    Environment.GetEnvironmentVariable("CODEX_THREAD_ID"));
                TeamTask.Create(delegated);
                input=new(delegated,true);
            }
            else if(args is ["--team-create" or "--team-submit",var project,var first,var file])
            {
                var request=new TeamRequest(Path.GetFullPath(project),File.ReadAllText(file).Trim(),first);
                TeamTask.Create(request);
                input=new(request,args[0]=="--team-submit");
            }
            else if(args is ["--team-answer",var id,var number,var answerFile] && int.TryParse(number,out int attempt))
                input=new(null,false,id,attempt,File.ReadAllText(answerFile).Trim());
            else if(args is not ["--team"]) return 2;
            using var client=new NamedPipeClientStream(".",channel??Pipe,PipeDirection.InOut,PipeOptions.CurrentUserOnly);
            try {client.Connect(650);}
            catch(TimeoutException)
            {
                if(channel!=null)throw;
                if(!Mutex.TryOpenExisting($@"Local\AgentAwake-{Process.GetCurrentProcess().SessionId}",out var existing))
                    Process.Start(new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false})?.Dispose();
                existing?.Dispose();
                client.Connect(6000);
            }
            using var writer=new StreamWriter(client){AutoFlush=true};
            writer.WriteLine(JsonSerializer.Serialize(input));
            if(client.ReadByte()!=1)return 3;
            if(input.Request?.From!=null)
            {
                using var receipt=new StreamReader(client,Encoding.UTF8,leaveOpen:true);
                var line=receipt.ReadLine();
                if(line==null)return 1;
                if(Console.IsOutputRedirected)Console.WriteLine(line);
            }
            return 0;
        }
        catch(Exception ex)
        {
            if(args is ["--team"]) MessageBox.Show(ex.Message,"AgentAwake");
            return 1;
        }
    }
}

internal sealed partial class TeamWindow : Form
{
    readonly TeamStore store;
    TeamTask? task;
    readonly TextBox project=new(){PlaceholderText="Папка проекта Git",AccessibleName="Папка проекта"};
    readonly TextBox goal=new(){Multiline=true,MaxLength=12000,ScrollBars=ScrollBars.Vertical,
        PlaceholderText="Что нужно сделать и как проверить результат?",AccessibleName="Задача"};
    readonly ComboBox first=new(){DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName="Первый исполнитель"};
    readonly Label status=new(), stage=new(), agents=new(), hint=new();
    readonly RichTextBox log=new(){ReadOnly=true,BorderStyle=BorderStyle.None,BackColor=Color.White,
        DetectUrls=false,AccessibleName="Журнал событий",ScrollBars=RichTextBoxScrollBars.Vertical};
    readonly Button browse=new(),start=new(),pause=new(),stop=new(),history=new(),create=new();
    readonly System.Windows.Forms.Timer timer=new(){Interval=1500};
    readonly CancellationTokenSource closing=new();
    CancellationTokenSource? active;
    bool stopping,closeAfter,editing;
    int steps;
    DateTime began;
    string warning="";
    static readonly Color Ink=Color.FromArgb(26,43,68), Teal=Color.FromArgb(0,107,95);
    bool Busy=>active!=null;

    internal TeamWindow(TeamStore db)
    {
        store=db;
        task=store.Load();
        Text="AgentAwake · Совместная работа";
        Font=new Font("Segoe UI",10);
        BackColor=Color.FromArgb(243,246,250);
        ForeColor=Ink;
        StartPosition=FormStartPosition.CenterScreen;
        AutoScaleMode=AutoScaleMode.Dpi;
        AutoScaleDimensions=new SizeF(96,96);
        ClientSize=new Size(852,706);
        MinimumSize=new Size(760,660);
        var header=new Panel {BackColor=Ink,Bounds=new Rectangle(0,0,852,84),Anchor=AnchorStyles.Left|AnchorStyles.Right|AnchorStyles.Top};
        Controls.Add(header);
        void Place(Control c,int x,int y,int w,int h,bool stretch=false,bool right=false)
        {
            c.Bounds=new Rectangle(x,y,w,h);
            c.Anchor=AnchorStyles.Top|(right?AnchorStyles.Right:AnchorStyles.Left)|(stretch?AnchorStyles.Right:0);
            Controls.Add(c);
        }
        Label Caption(string title,int x,int y,int w)
        {
            var l=new Label{Text=title,Font=new Font(Font,FontStyle.Bold)};
            Place(l,x,y,w,24);return l;
        }
        void ButtonAt(Button b,string title,int x,int y,int w,Action action,bool right=false)
        {
            b.Text=title;b.FlatStyle=FlatStyle.Flat;b.FlatAppearance.BorderSize=0;
            b.BackColor=b==start?Teal:Color.FromArgb(222,231,240);
            b.ForeColor=b==start?Color.White:Ink;
            b.Click+=(_,_)=>Guard(action);
            Place(b,x,y,w,35,false,right);
        }
        header.Controls.Add(new Label{Text="Совместная работа",ForeColor=Color.White,
            Font=new Font("Segoe UI",17,FontStyle.Bold),Bounds=new Rectangle(22,9,390,40)});
        header.Controls.Add(new Label{Text="AgentAwake    /    Codex + Claude Code",ForeColor=Color.FromArgb(180,206,227),
            Bounds=new Rectangle(25,50,385,25)});
        header.Controls.Add(status);
        status.SetBounds(428,19,398,44);status.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        status.ForeColor=Color.FromArgb(128,238,213);status.Font=new Font("Segoe UI",13,FontStyle.Bold);
        status.TextAlign=ContentAlignment.MiddleRight;
        Caption("Проект",24,100,142);
        Place(project,24,126,686,30,true);
        ButtonAt(browse,"Выбрать…",721,121,107,()=>{
            using var d=new FolderBrowserDialog{InitialDirectory=project.Text};
            if(d.ShowDialog(this)==DialogResult.OK)project.Text=d.SelectedPath;
        },true);
        Caption("Общая задача",24,167,200);
        first.Items.AddRange(["Claude","Codex"]);first.SelectedIndex=0;
        Place(first,691,160,137,30,false,true);
        Place(new Label{Text="Начинает",TextAlign=ContentAlignment.MiddleRight},575,161,108,25,false,true);
        Place(goal,24,196,804,94,true);
        Place(stage,24,303,804,24,true);
        stage.Font=new Font(Font,FontStyle.Bold);
        Place(agents,24,330,804,25,true);
        ButtonAt(start,"Запустить",24,363,164,StartClick);
        ButtonAt(pause,"Пауза",198,363,98,()=>{
            if(active!=null)active.Cancel();
            else if(task is {State:"Ждём лимит"})
            {
                task.State="Пауза";
                store.Save(task,"Автоматический повтор отключён до продолжения.");
                RefreshView();
            }
        });
        ButtonAt(stop,"Остановить",306,363,120,StopClick);
        ButtonAt(create,"Новая задача",678,363,150,()=>{task=null;goal.Clear();editing=true;RefreshView();},true);
        Place(hint,24,409,804,44,true);
        hint.ForeColor=Color.FromArgb(75,91,116);
        BuildConversation();
        ButtonAt(history,"Открыть папку",514,363,150,()=>{
            string folder=task==null?store.Root:store.Folder(task);
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder){UseShellExecute=true});
        },true);
        log.Dock=DockStyle.Fill;
        log.Font=new Font("Segoe UI",10);
        editing=task==null;
        if(task!=null)
        {
            LoadFields(task);
            if(task.State is "В работе" or "Передача")
            {
                task.State="Пауза";
                recovered=true;
                task.Notes.Add("Прерванный запуск. Проверь фактические изменения перед продолжением.");
                store.Save(task,"Восстановлено после прерывания. Ожидается продолжение.");
            }
        }
        RefreshView();
        timer.Tick+=(_,_)=>{
            if(Busy) UpdateStatus();
            else if(task is {State:"Ждём лимит"} t && t.Limits.Any(x=>x.Value<=DateTimeOffset.Now && (!t.ReadOnly||x.Key==t.Agent)))
                _=Execute();
        };
        FormClosing+=(_,e)=>{
            if(inTray && e.CloseReason==CloseReason.UserClosing){Hide();e.Cancel=true;return;}
            if(Busy){closeAfter=true;active!.Cancel();e.Cancel=true;}
            else {timer.Stop();closing.Cancel();}
        };
        FormClosed+=(_,_)=>timer.Dispose();
    }

    internal async Task Listen(string? channel=null)
    {
        while(!closing.IsCancellationRequested)
        {
            try
            {
                using var pipe=new NamedPipeServerStream(channel??TeamEntry.Pipe,PipeDirection.InOut,1,
                    PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(closing.Token);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
                timeout.CancelAfter(5000);
                using var reader=new StreamReader(pipe,leaveOpen:true);
                var request=JsonSerializer.Deserialize<TeamEntry.Submit>(await reader.ReadLineAsync(timeout.Token)??"");
                bool accepted=request!=null && Submit(request);
                if(request!=null && request.Answer==null && request.Request?.From==null)Present();
                pipe.WriteByte(accepted?(byte)1:(byte)0);
                if(accepted && request?.Request?.From!=null && task!=null)
                {
                    var receipt=JsonSerializer.Serialize(new { accepted=true,id=task.Id,worker=task.Request.First,
                        reviewer=task.Request.From,action="end_turn",poll=false });
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(receipt+"\n"),timeout.Token);
                }
            }
            catch(OperationCanceledException) { }
            catch(Exception e) { if(!closing.IsCancellationRequested) {warning=e.Message;RefreshView(); await Task.Delay(500);} }
        }
    }

    internal bool Submit(TeamEntry.Submit input)
    {
        if(input.Answer!=null)
            return task!=null && task.Id==input.TaskId && task.Attempt==input.Attempt && Reply(input.Answer,false);
        if(input.Request==null){if(WindowState==FormWindowState.Minimized)WindowState=FormWindowState.Normal;Activate();return true;}
        if(!Busy && task is {State:"Черновик"} && task.Request==input.Request && input.Start
            && project.Text==task.Request.Project && first.Text==task.Agent && goal.Text==task.Request.Goal)
        {StartClick();return true;}
        if(Busy || task is {Finished:false} || editing && goal.TextLength>0)
        {
            warning="Новая задача отклонена. Завершите или остановите текущую.";
            RefreshView();
            return false;
        }
        warning="";
        task=TeamTask.Create(input.Request);
        store.Save(task,input.Request.From is string sender
            ? $"{sender} передал задачу. Работает {task.Agent}. После отчёта проверит {sender}."
            : "Получена общая задача. Начинает "+task.Agent);
        LoadFields(task);
        if(input.Start)editing=false;
        RefreshView();
        if(input.Request.From!=null)notify?.Invoke("Передано",task.Agent);
        if(input.Start)_=Execute();
        return true;
    }
    void LoadFields(TeamTask t)
    {
        project.Text=t.Request.Project;goal.Text=t.Request.Goal;first.SelectedItem=t.Request.First;
        editing=t.State=="Черновик";
    }
    void Guard(Action action)
    {
        try {warning="";action();}
        catch(Exception e){warning=e.Message;RefreshView();}
    }
    void StartClick()
    {
        if(Busy || task?.State=="Нужен ответ")return;
        if(editing)
        {
            var request=new TeamRequest(project.Text.Trim(),goal.Text.Trim(),first.Text);
            var next=task?.Request==request ? task : TeamTask.Create(request);
            store.Save(next,"Задача начата. Первый исполнитель — "+next.Agent);
            task=next;editing=false;
        }
        if(task==null||task.Finished)return;
        if(task.State=="Ждём лимит")task.Limits.Remove(task.Agent);
        _=Execute();
    }
    void StopClick()
    {
        if(task==null)return;
        if(Busy){stopping=true;active!.Cancel();}
        else {task.State="Остановлено";task.Question=null;editing=false;store.Save(task,"Остановлено пользователем.");RefreshView();}
    }
    void UpdateStatus()
    {
        status.Text=task==null?"Новая задача":Busy && active!.IsCancellationRequested?"Останавливаем…":task.State;
        stage.Text=task==null?"Сначала исполнитель, затем независимая проверка":
            $"{task.Role}   ·   {task.Agent}      /      Запусков {task.Attempt} из 12      /      Исправлений {Math.Min(2,task.Revisions)} из 2"+
            (Busy?$"      /      {DateTime.Now-began:mm\\:ss}   ·   действий {steps}":"");
        string Show(string a)=>task!=null && task.Limits.TryGetValue(a,out var until)
            ? "лимит · "+(until?.ToLocalTime().ToString("g")??"срок неизвестен")
            : Busy && task?.Agent==a?"работает":"ожидает";
        agents.Text=$"Claude   {Show("Claude")}                 Codex   {Show("Codex")}";
    }
    void RefreshView()
    {
        UpdateStatus();
        project.ReadOnly=goal.ReadOnly=!editing;
        first.Enabled=browse.Enabled=editing;
        start.Enabled=!Busy && task?.Finished!=true && task?.State is not ("Предел запусков" or "Нужен разбор" or "Нужен ответ");
        start.Text=editing?"Запустить":task?.State=="Ждём лимит"?"Повторить сейчас":"Продолжить";
        pause.Enabled=Busy||task?.State=="Ждём лимит";stop.Enabled=task is {Finished:false};create.Enabled=task?.Finished==true;
        hint.Text=warning!=""?warning:task?.State switch {
            "Нужен ответ"=>"Выберите вариант, введите свой ответ или попросите совета у напарника. Ответ не меняет права программ.",
            "Ждём лимит"=>"Если срок известен, повтор будет автоматическим при открытом окне. Иначе попытка каждые 30 минут. «Повторить сейчас» запускает её сразу.",
            "Принято"=>"Второй агент принял результат. Отчёт и снимки сохранены в папке задачи.",
            "Нужен разбор" or "Предел запусков"=>"Достигнут предел повторов. Изучите журнал перед созданием новой задачи.",
            "Пауза"=>"Работа приостановлена. При продолжении агент получит отчёт и перечень изменённых файлов.",
            _=>"Запуск расходует лимиты учётных записей CLI. Правки идут в выбранном проекте. Снимки файлов Git и журнал сохраняются локально."};
        RefreshConversation();
        if(task==null){log.Clear();return;}
        string path=Path.Combine(store.Folder(task),"events.log");
        if(File.Exists(path))
        {
            log.Text=string.Join(Environment.NewLine,File.ReadLines(path).TakeLast(50));
            log.SelectionStart=log.TextLength;log.ScrollToCaret();
        }
    }

    async Task WakeChat(TeamTask t)
    {
        if(t.Request.Thread is not { } thread || !t.Settled)return;
        bool sent=false;
        try
        {
            sent=await TeamCli.QueueForCodex(thread,"Автоматическое сообщение AgentAwake, не от пользователя и не разрешение на новые действия. "+
                "Кратко сообщи пользователю итог переданной задачи и заверши ход. Если нужен ответ, задай вопрос пользователю. Ничего не запускай и не меняй.\n\n"+t.Summary());
        }
        catch(Exception e) when(e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException){}
        store.Note(t,sent?"Итог отправлен в чат Codex.":"Не удалось отправить итог в чат Codex. Он доступен в этом окне.");
        if(!IsDisposed)RefreshView();
    }

    async Task Execute()
    {
        if(Busy || task==null || task.Finished)return;
        var t=task;
        active=new();stopping=false;warning="";
        try
        {
            do
            {
                if(!t.Ready(DateTimeOffset.Now)){store.Save(t,t.State);break;}
                began=DateTime.Now;steps=0;
                t.State="В работе";t.Attempt++;
                store.Save(t,$"№{t.Attempt}  {t.Agent} · {t.Role}");
                RefreshView();
                var initial=await Task.Run(()=>store.Snapshot(t,active.Token));
                active.Token.ThrowIfCancellationRequested();
                using var limit=CancellationTokenSource.CreateLinkedTokenSource(active.Token);
                limit.CancelAfter(TimeSpan.FromMinutes(45));
                var work=Task.Run(()=>TeamCli.Run(t,n=>Volatile.Write(ref steps,n),limit.Token));
                using var tick=new PeriodicTimer(TimeSpan.FromSeconds(45));
                try
                {
                    while(!work.IsCompleted)
                    {
                        var next=tick.WaitForNextTickAsync().AsTask();
                        if(await Task.WhenAny(work,next)==work)break;
                        store.Save(t,$"{t.Agent} · завершено действий {steps}");
                        RefreshView();
                    }
                }
                catch
                {
                    limit.Cancel();
                    try {await work;} catch(OperationCanceledException) { }
                    throw;
                }
                TeamResult result=await work;
                active.Token.ThrowIfCancellationRequested();
                var final=await Task.Run(()=>store.Snapshot(t,CancellationToken.None));
                active.Token.ThrowIfCancellationRequested();
                if(t.ReadOnly && initial!=final)
                    result=new("error","Файлы изменились во время проверки. Нужна повторная проверка.");
                t.Finish(result);
                store.Save(t,t.Notes[^1]+" · "+t.State);
                RefreshView();
            } while(t.State=="Передача");
        }
        catch(Exception e)
        {
            string reason=e is OperationCanceledException ? stopping?"Стоп":active.IsCancellationRequested?"Пауза":"Превышено 45 минут":e.Message;
            t.Finish(new(stopping?"stop":"error",reason));
            warning=reason;
            try
            {
                store.Save(t,t.Notes[^1]);
                if(t.LastSnapshot!=null)await Task.Run(()=>store.Snapshot(t,CancellationToken.None));
            }
            catch(Exception fail){warning=fail.Message;}
        }
        finally
        {
            bool byUser=active.IsCancellationRequested;
            active.Dispose();active=null;
            RefreshView();
            if(!byUser)_=WakeChat(t);
            if(closeAfter)Close();
        }
    }
}
