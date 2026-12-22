using static TeamText;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

internal static class TeamCli
{
    internal static string Find(string tool)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new List<string> { Path.Combine(home,".local","bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","cmd") };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(d=>d.Trim('"')).Where(Path.IsPathFullyQualified));
        string ext = Path.Combine(home,".vscode","extensions");
        if (tool=="codex" && Directory.Exists(ext))
            dirs.AddRange(Directory.GetDirectories(ext,"openai.chatgpt-*-win32-x64")
                .OrderByDescending(Directory.GetLastWriteTimeUtc).Select(d=>Path.Combine(d,"bin","windows-x86_64")));
        return dirs.Select(d=>Path.Combine(d,tool+".exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException(T("{0} was not found",tool+".exe"));
    }

    // Worker is started inside a job before it receives its request. Nothing in the project
    // starts until assignment succeeds. Closing the coordinator also terminates the tree.
    internal static int Worker()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var t = JsonSerializer.Deserialize<TeamTask>(Console.In.ReadToEnd())!;
            bool claude = t.Agent=="Claude";
            var start = new ProcessStartInfo(Find(claude?"claude":"codex"))
            {
                CreateNoWindow=true, UseShellExecute=false, RedirectStandardInput=true,
                StandardInputEncoding=new UTF8Encoding(false), WorkingDirectory=t.Request.Project,
                RedirectStandardOutput=true, RedirectStandardError=true,
                StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
            };
            foreach (var key in new[]{"OPENAI_API_KEY","CODEX_API_KEY","ANTHROPIC_API_KEY","ANTHROPIC_AUTH_TOKEN",
                "ANTHROPIC_BASE_URL","OPENAI_BASE_URL","CLAUDE_CODE_USE_BEDROCK","CLAUDE_CODE_USE_VERTEX","CLAUDE_CODE_USE_FOUNDRY"})
                start.Environment.Remove(key);
            string[] args = claude
              // Project settings can define hooks, and the previous agent could have written them.
              ? ["-p","--setting-sources","user","--output-format","stream-json","--verbose","--no-session-persistence","--strict-mcp-config",
                "--no-chrome","--disable-slash-commands","--permission-mode",t.ReadOnly?"dontAsk":"acceptEdits",
                "--tools",t.AdviserFor!=null?"Read,Glob,Grep":t.Review?"Read,Glob,Grep,Bash":"Read,Glob,Grep,Edit,Write,Bash",
                // Nobody can answer a permission prompt here, so the test runners are allowed up front.
                ..t.AdviserFor!=null?Array.Empty<string>():["--allowedTools",..TestCommands]]
              // A reviewer needs to write build output. The coordinator compares source snapshots
              // around the review and rejects the verdict if a source file changed.
              : ["exec","--ephemeral","--json","--color","never","--sandbox",t.AdviserFor!=null?"read-only":"workspace-write",
                 "-c","approval_policy=\"never\"","-c","features.multi_agent=false","-"];
            foreach(var arg in args) start.ArgumentList.Add(arg);
            using var p = Process.Start(start)!;
            var errors = Task.Run(async ()=>{
                while(await p.StandardError.ReadLineAsync() is { } line)
                    if(IsLimit(line)) Console.Error.WriteLine("usage_limit_reached");
            });
            p.StandardInput.Write(t.Prompt());
            p.StandardInput.Close();
            while(p.StandardOutput.ReadLine() is { } line) Console.WriteLine(line);
            p.WaitForExit();
            errors.GetAwaiter().GetResult();
            return p.ExitCode;
        }
        catch(Exception ex) { Console.Error.WriteLine(ex.GetType().Name); return 101; }
    }

    // Wakes the Codex chat that handed the task over. Codex starts one turn when the message arrives.
    internal static Func<string,string,Task<bool>> QueueForCodex=async (thread,message)=>{
        var start=new ProcessStartInfo(Find("codex")){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{"queue","--thread",thread,"--message",message})start.ArgumentList.Add(arg);
        using var p=Process.Start(start)!;
        _=p.StandardOutput.ReadToEndAsync();
        _=p.StandardError.ReadToEndAsync();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try{await p.WaitForExitAsync(limit.Token);}
        catch(OperationCanceledException){p.Kill(true);return false;}
        return p.ExitCode==0;
    };

    static readonly string[] TestCommands=["Bash(python *)","Bash(node *)","Bash(dotnet *)"];

    // Codex reports the reset only as local text: "try again at 9:20 PM." or
    // "try again at Dec 19th, 2026 3:08 AM."
    internal static DateTimeOffset? ResetTime(string text,DateTimeOffset now)
    {
        var m=Regex.Match(text,@"try again at (?:(?<date>[A-Z][a-z]{2} \d{1,2})(?:st|nd|rd|th), (?<year>\d{4}) )?(?<time>\d{1,2}:\d{2} [AP]M)",
            RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(200));
        if(!m.Success)return null;
        bool dated=m.Groups["date"].Success;
        string value=dated?$"{m.Groups["date"].Value} {m.Groups["year"].Value} {m.Groups["time"].Value}":m.Groups["time"].Value;
        if(!DateTime.TryParseExact(value,dated?"MMM d yyyy h:mm tt":"h:mm tt",
            System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out var parsed))return null;
        var local=now.LocalDateTime;
        if(!dated)
        {
            parsed=local.Date+parsed.TimeOfDay;
            if(parsed<local.AddMinutes(-5))parsed=parsed.AddDays(1);
        }
        // The text has minute precision, so wait out that minute.
        return new DateTimeOffset(DateTime.SpecifyKind(parsed,DateTimeKind.Local)).AddMinutes(1);
    }

    internal static bool IsLimit(string text) => Regex.IsMatch(text,
        @"usage_limit_reached|rate_limit_error|you.ve hit your (usage |session |weekly )?limit|usage limit reached|out of extra usage|rate limit exceeded|quota exceeded|you.ve reached your .*limit",
        RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(200));

    internal sealed class Output
    {
        string message="",error="";
        bool failed,limited;
        DateTimeOffset? reset;
        internal int Steps;
        static string Field(JsonElement e,string name) => e.ValueKind==JsonValueKind.Object && e.TryGetProperty(name,out var v) ? v.ToString() : "";
        internal void Accept(string line)
        {
            try
            {
                using var doc=JsonDocument.Parse(line);
                var e=doc.RootElement;
                string type=Field(e,"type");
                if(type=="rate_limit_event" && e.TryGetProperty("rate_limit_info",out var info) && Field(info,"status")=="rejected")
                {
                    limited=true;
                    if(long.TryParse(Field(info,"resetsAt"),out long epoch) && epoch is >0 and <253402300799)
                        reset=DateTimeOffset.FromUnixTimeSeconds(epoch);
                }
                if(type=="item.completed" && e.TryGetProperty("item",out var item))
                {
                    if(Field(item,"type")=="agent_message") message=Field(item,"text");
                    else Interlocked.Increment(ref Steps);
                }
                if(type=="user") Interlocked.Increment(ref Steps);
                if(type=="assistant" && Field(e,"error")=="rate_limit") limited=true;
                if(type=="result")
                {
                    message=Field(e,"result");
                    failed=Field(e,"is_error").Equals("true",StringComparison.OrdinalIgnoreCase);
                    if(failed) error=message;
                }
                if(type is "error" or "turn.failed")
                {
                    error=Field(e,"message")+" "+Field(e,"error");
                    failed=type=="turn.failed";
                }
            }
            catch(JsonException) { if(IsLimit(line)) limited=true; }
        }
        internal TeamResult Result(int code,string stderr)
        {
            if(limited || ((failed||code!=0||message=="") && IsLimit(error+" "+stderr+" "+message)))
            {
                reset??=ResetTime(error+" "+message,DateTimeOffset.Now);
                return new("limit",reset is null?T("The reset time is unknown. Retrying every 30 minutes."):T("Retry after {0}",reset.Value.ToLocalTime().ToString("g")),reset);
            }
            if(failed || code!=0)
                return new("error",T("The CLI exited with code {0}.",code)+" "+Clean(error==""?stderr:error,360));
            string[] lines=message.Trim().ReplaceLineEndings("\n").Split('\n',2);
            if(lines.Length==2 && lines[0].Trim() is "READY" or "PASS" or "FIX" or "BLOCKED" or "ASK" or "ADVICE" && !string.IsNullOrWhiteSpace(lines[1]))
                return new(lines[0].Trim(),Clean(lines[1],2000));
            if(message.TrimEnd().EndsWith('?'))return new("ASK",Clean(message,2000));
            return new("error",T("The report has no clear verdict.")+" "+Clean(message,500));
        }
        static string Clean(string value,int count) => Regex.Replace(value[..Math.Min(value.Length,count)],
            @"(?i)(bearer\s+|sk-|(?:token|password|api_key)\s*[:=]\s*)[^\s,]+","["+T("hidden")+"]");
    }

    internal static async Task<TeamResult> Run(TeamTask t, Action<int> progress,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Find(t.Agent.ToLowerInvariant());
        using var job=new TeamJob();
        var start = new ProcessStartInfo(Environment.ProcessPath!,"--team-worker")
        {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true,
            RedirectStandardError=true, StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
        };
        using var p=Process.Start(start)!;
        try
        {
            job.Add(p);
            var output=new Output();
            var stderr=p.StandardError.ReadToEndAsync();
            var reader=Task.Run(async ()=>{
                int seen=0;
                while(await p.StandardOutput.ReadLineAsync() is { } line)
                {
                    output.Accept(line);
                    if(seen!=output.Steps) progress(seen=output.Steps);
                }
            });
            cancel.ThrowIfCancellationRequested();
            await p.StandardInput.WriteAsync(JsonSerializer.Serialize(t));
            p.StandardInput.Close();
            await p.WaitForExitAsync(cancel);
            await reader;
            return output.Result(p.ExitCode,await stderr);
        }
        finally
        {
            p.StandardInput.Close();
            job.Drain();
            if(!p.HasExited) p.Kill(true);
            await p.WaitForExitAsync();
        }
    }
}

internal sealed class TeamJob : IDisposable
{
    readonly SafeFileHandle handle=CreateJobObjectW(IntPtr.Zero,null);
    [StructLayout(LayoutKind.Sequential)]
    struct Limits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint Min,Max;
        public uint Count;
        public nuint Affinity;
        public uint Priority,Scheduling;
        public ulong A,B,C,D,E,F;
        public nuint G,H,I,J;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Accounting { public long A,B,C,D; public uint Faults,Total,Active,Ended; }
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObjectW(IntPtr options,string? name);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle h,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle h,int kind,ref Limits data,int size);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool QueryInformationJobObject(SafeFileHandle h,int kind,out Accounting data,int size,IntPtr returned);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool TerminateJobObject(SafeFileHandle h,uint code);
    public TeamJob()
    {
        var limits=new Limits {Flags=0x2000};
        if(!SetInformationJobObject(handle,9,ref limits,Marshal.SizeOf<Limits>()))
            throw new System.ComponentModel.Win32Exception();
    }
    public void Add(Process p)
    {
        if(!AssignProcessToJobObject(handle,p.Handle)) throw new System.ComponentModel.Win32Exception();
    }
    public void Drain()
    {
        if(!TerminateJobObject(handle,1)) throw new System.ComponentModel.Win32Exception();
        for(int i=0;i<200;i++)
        {
            if(!QueryInformationJobObject(handle,1,out var info,Marshal.SizeOf<Accounting>(),IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception();
            if(info.Active==0) return;
            Thread.Sleep(25);
        }
        throw new IOException(T("Could not confirm that all processes stopped. The handover was cancelled."));
    }
    public void Dispose()=>handle.Dispose();
}
