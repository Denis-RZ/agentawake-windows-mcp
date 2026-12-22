using static TeamText;
internal sealed partial class TeamWindow
{
    readonly TabControl tabs=new();
    readonly TabPage conversation=new(T("Conversation")), questions=new(T("Questions")), events=new(T("Event log"));
    readonly RichTextBox messages=Viewer(T("Conversation")), question=Viewer(T("Question from the agent"));
    readonly ComboBox options=new(){Dock=DockStyle.Fill,DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName=T("Options")};
    readonly TextBox reply=new(){Dock=DockStyle.Fill,MaxLength=2000,AccessibleName=T("Your answer"),PlaceholderText=T("Type your answer")};
    readonly Button send=new(){Text=T("Send"),Dock=DockStyle.Fill,BackColor=Teal,ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
    readonly Button consult=new(){Text=T("Ask the partner"),Dock=DockStyle.Fill,FlatStyle=FlatStyle.Flat};
    Action<string,string>? notify;
    string? shownQuestion,previousState;
    bool inTray,recovered;
    internal bool WaitingForAnswer=>task?.State=="Needs an answer";
    internal bool NeedsAttention=>task?.State is "Needs an answer" or "Paused" or "Needs a decision" or "Run cap reached";

    static RichTextBox Viewer(string title)=>new(){ReadOnly=true,BackColor=Color.White,Dock=DockStyle.Fill,
        BorderStyle=BorderStyle.None,DetectUrls=false,AccessibleName=title,ScrollBars=RichTextBoxScrollBars.Vertical};

    internal void Attach(Action<string,string> callback,string? channel=null)
    {
        inTray=true;
        notify=callback;
        _=Handle;
        timer.Start();
        _=Listen(channel);
        // The constructor has already recorded this state, so RefreshView will not report it.
        if(WaitingForAnswer||recovered||task?.State=="Waiting for limit")callback(task!.State,task.Agent);
        if(recovered)_=WakeChat(task!);
    }
    internal void Shutdown()
    {
        timer.Stop();
        timer.Dispose();
        closing.Cancel();
        active?.Cancel();
        notify=null;
        Dispose();
    }
    internal void Present()
    {
        if(!Visible)Show();
        if(WindowState==FormWindowState.Minimized)WindowState=FormWindowState.Normal;
        if(WaitingForAnswer)tabs.SelectedTab=questions;
        Activate();
    }
    void BuildConversation()
    {
        tabs.Bounds=new Rectangle(24,461,804,226);
        tabs.Anchor=AnchorStyles.Left|AnchorStyles.Top|AnchorStyles.Bottom|AnchorStyles.Right;
        Controls.Add(tabs);
        tabs.TabPages.AddRange([conversation,questions,events]);
        foreach(TabPage page in tabs.TabPages){page.BackColor=Color.White;page.Padding=new Padding(9);}
        conversation.Controls.Add(messages);
        events.Controls.Add(log);
        var panel=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=3,Margin=Padding.Empty};
        questions.Controls.Add(panel);
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,174));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,116));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute,40));
        panel.Controls.Add(question,0,0);panel.SetColumnSpan(question,3);
        panel.Controls.Add(options,0,1);panel.SetColumnSpan(options,3);
        panel.Controls.Add(reply,0,2);panel.Controls.Add(consult,1,2);panel.Controls.Add(send,2,2);
        options.SelectedIndexChanged+=(_,_)=>{if(options.SelectedIndex>0)reply.Text=options.Text;else reply.Clear();};
        send.Click+=(_,_)=>Guard(()=>Reply(reply.Text,false));
        consult.Click+=(_,_)=>Guard(()=>Reply("",true));
        reply.TextChanged+=(_,_)=>send.Enabled=WaitingForAnswer&&!Busy&&!string.IsNullOrWhiteSpace(reply.Text);
    }
    internal bool Reply(string text,bool advice)
    {
        if(Busy||task==null||!task.Respond(text,advice))return false;
        store.Save(task,task.Notes[^1]);
        warning="";
        tabs.SelectedTab=conversation;
        _=Execute();
        return true;
    }
    void RefreshConversation()
    {
        var t=task;
        string body=t==null?T("Reports from the worker and the reviewer will appear here."):string.Join("\n\n",
            new[]{T("Task")+"\n"+t.Request.Goal}.Concat(t.Notes));
        if(messages.Text!=body)
        {
            messages.Text=body;
            messages.SelectionStart=messages.TextLength;
            messages.ScrollToCaret();
        }
        bool pending=WaitingForAnswer;
        questions.Text=pending?T("Questions (1)"):T("Questions");
        string? key=pending?t!.Id+"-"+t.Attempt:null;
        if(key!=shownQuestion || question.TextLength==0)
        {
            shownQuestion=key;
            reply.Clear();options.Items.Clear();
            question.Text=pending?$"{t!.Agent} · {T(t.Role)}\n{t.Question}":T("No questions are waiting for an answer.");
            if(pending)
            {
                options.Items.Add(T("Choose an option or type your own answer"));
                foreach(var line in t!.Question!.ReplaceLineEndings("\n").Split('\n').Select(s=>s.Trim()).Where(s=>s.StartsWith("- ")).Take(5))
                    options.Items.Add(line[2..]);
                options.SelectedIndex=0;
                tabs.SelectedTab=questions;
            }
        }
        reply.Enabled=pending&&!Busy;
        send.Enabled=reply.Enabled&&!string.IsNullOrWhiteSpace(reply.Text);
        options.Enabled=reply.Enabled&&options.Items.Count>1;
        consult.Text=pending?T("Ask {0}",t!.Other):T("Ask the partner");
        consult.Enabled=reply.Enabled&&!t!.Limits.ContainsKey(t.Other);
        if(previousState!=t?.State)
        {
            previousState=t?.State;
            if(t!=null)notify?.Invoke(t.State,t.Agent);
        }
    }
}
