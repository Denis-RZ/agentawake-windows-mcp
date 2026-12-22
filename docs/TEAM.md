# Teamwork in AgentAwake

[Русский](TEAM.ru.md)

One agent, Codex or Claude Code, does a task. The other reviews it. AgentAwake runs on your computer, starts them one after the other, and passes the reports between them. Waiting uses no tokens.

The window follows the Windows display language: English, Russian, Simplified Chinese, or Traditional Chinese, with English for all other languages. The agents write their reports and questions in the language of the task, so you can describe a task in any language.

**Use it only with projects you trust.** The agents run under your Windows account, use the limits of your subscriptions, and change files without asking. Claude Code can run any `python`, `node`, or `dotnet` command outside a sandbox. Do not put secrets in a task.

## Use the window

1. Double-click the AgentAwake tray icon, or choose **Teamwork**.
2. Choose the root folder of a local Git project, describe one task and how to check it, and choose who starts.
3. Select **Start**. You can close the window: the work continues.

**Conversation** shows the reports, **Event log** shows the progress. If an agent needs a decision, you get a Windows notification and the question appears on **Questions**. Choose an option, type an answer, or ask the partner for advice. Do not edit the project while the agents work.

## Hand over a task from a chat

Write the task to a UTF-8 text file outside the project. Then run this command with the name of the **sender**. If Codex sends the task, Claude does it and a new Codex process reviews it.

~~~powershell
$exe = "$env:LOCALAPPDATA\Programs\AgentAwake\AgentAwake.exe"
& $exe --team-delegate "$HOME\MyProject" Codex "$HOME\brief.txt" | Out-String
~~~

The reply with `accepted: true` contains the task ID. Exit code 3 means the task was refused, usually because another task is not finished. The chat should then end its turn. The result comes back by itself:

- **Codex:** AgentAwake reads the chat ID from `CODEX_THREAD_ID` and sends one message with `codex queue`. Keep the chat open.
- **Claude Code:** the chat runs `AgentAwake.exe --team-wait ID` as a background command, which ends when the task is finished or needs you. After a question, start it again with the attempt number that it printed: `--team-wait ID ATTEMPT`.

To pass an answer from a chat, use `--team-answer ID ATTEMPT ANSWER_FILE`.

Reports in these messages stand between two random marks and are labeled as data, not instructions. This lowers the risk that a chat acts on text quoted in a report, but does not remove it.

## Rules and limits

- READY hands the work to the reviewer. PASS accepts it. FIX returns it for correction, at most two times.
- A run may take 45 minutes, and a task may use 12 runs. Runs refused by a usage limit do not count.
- When the worker reaches a usage limit, the other agent takes over. A reviewer is never replaced by the author. AgentAwake retries at the reset time, or every 30 minutes if the time is unknown.
- The reviewer can write to the project folder to build and test. If a file tracked by the snapshot changed during the review, the verdict is rejected. Files excluded by `.gitignore` and the `.git` folder are not checked.
- Claude Code settings and hooks from the project are not loaded. Your personal settings are.
- If AgentAwake restarts during a run, the task is paused and you get a notification.
- The agents are told not to commit or publish.

Reports, the log, and file snapshots are in `%LOCALAPPDATA%\AgentAwake\Team`. Snapshots cover tracked and new files that Git does not ignore, up to 1 GB. There is no automatic rollback or cleanup.

## Run the checks

With the .NET 10 SDK, Git, Codex, and Claude Code installed, run `dotnet run --project tests/team/TeamChecks.csproj`. The checks use fake agents and do not call a model. Add `-- --shots FOLDER` to save pictures of the window in every language.

To add a language, add a column to `TeamText.cs` and a case in `ColumnFor`.
