using System.Globalization;

/// <summary>
/// Text of the team window. English is both the key and the fallback for every other Windows
/// language. Agents are not covered here: they write in the language of the task they are given.
/// To add a language, add a column and a case in ColumnFor.
/// </summary>
internal static class TeamText
{
    internal static int Column=ColumnFor(CultureInfo.CurrentUICulture);

    internal static int ColumnFor(CultureInfo culture)
    {
        for(;!culture.Equals(CultureInfo.InvariantCulture);culture=culture.Parent)
            switch(culture.Name)
            {
                case "ru":return 1;
                case "zh-Hant":return 3;
                case "zh-Hans" or "zh":return 2;
            }
        return 0;
    }

    internal static string T(string english,params object?[] args)
    {
        string text=Column>0 && Rows.TryGetValue(english,out var row) ? row[Column] : english;
        return args.Length==0?text:string.Format(CultureInfo.CurrentCulture,text,args);
    }

    // Versions before 1.9.6 stored the state of a task in Russian.
    internal static string StateKey(string stored)=>
        States.FirstOrDefault(s=>Rows[s][1]==stored)??stored;

    internal static readonly string[] States=["Draft","Running","Handing over","Waiting for limit","Needs an answer",
        "Needs a decision","Run cap reached","Paused","Accepted","Stopped"];

    // English, Russian, Simplified Chinese, Traditional Chinese.
    internal static readonly Dictionary<string,string[]> Rows=new string[][]
    {
        ["Draft","Черновик","草稿","草稿"],
        ["Running","В работе","进行中","進行中"],
        ["Handing over","Передача","交接中","交接中"],
        ["Waiting for limit","Ждём лимит","等待额度恢复","等待額度恢復"],
        ["Needs an answer","Нужен ответ","需要答复","需要回覆"],
        ["Needs a decision","Нужен разбор","需要人工处理","需要人工處理"],
        ["Run cap reached","Предел запусков","已达运行上限","已達執行上限"],
        ["Paused","Пауза","已暂停","已暫停"],
        ["Accepted","Принято","已通过","已通過"],
        ["Stopped","Остановлено","已停止","已停止"],

        ["Teamwork","Совместная работа","协作","協作"],
        ["Teamwork…","Совместная работа…","协作…","協作…"],
        ["Answer {0}…","Нужен ответ · {0}…","答复 {0}…","回覆 {0}…"],
        ["Could not open the task. Check the AgentAwake log.","Не удалось открыть задачу. Проверьте журнал AgentAwake.","无法打开任务。请查看 AgentAwake 日志。","無法開啟工作。請查看 AgentAwake 記錄。"],
        ["{0} is waiting for your decision. Open Questions in AgentAwake.","{0} ждёт вашего решения. Откройте «Вопросы» в AgentAwake.","{0} 正在等待您的决定。请在 AgentAwake 中打开“问题”。","{0} 正在等待您的決定。請在 AgentAwake 中開啟「問題」。"],
        ["{0} started a task that was handed to it. You can stop it in the Teamwork window.","{0} начал переданную ему задачу. Остановить её можно в окне «Совместная работа».","{0} 已开始执行交给它的任务。您可以在“协作”窗口中停止。","{0} 已開始執行交給它的工作。您可以在「協作」視窗中停止。"],
        ["The review is finished. The result is on the Conversation tab.","Проверка закончена. Результат доступен во вкладке «Переписка».","审查已完成。结果在“对话”选项卡中。","審查已完成。結果在「對話」索引標籤中。"],
        ["The work is waiting for a usage limit to reset. See the event log.","Работа ждёт восстановления лимита. Подробности в журнале.","工作正在等待使用额度恢复。详情见事件日志。","工作正在等待使用額度恢復。詳情請見事件記錄。"],
        ["The work is paused. Open Teamwork to continue.","Работа приостановлена. Откройте «Совместная работа», чтобы продолжить.","工作已暂停。打开“协作”以继续。","工作已暫停。開啟「協作」以繼續。"],

        ["Conversation","Переписка","对话","對話"],
        ["Questions","Вопросы","问题","問題"],
        ["Questions (1)","Вопросы (1)","问题 (1)","問題 (1)"],
        ["Event log","Журнал событий","事件日志","事件記錄"],
        ["Question from the agent","Вопрос агента","代理的问题","代理的問題"],
        ["Options","Варианты","选项","選項"],
        ["Your answer","Ваш ответ","您的答复","您的回覆"],
        ["Type your answer","Введите свой ответ","输入您的答复","輸入您的回覆"],
        ["Send","Ответить","发送","傳送"],
        ["Ask the partner","Спросить напарника","询问搭档","詢問搭檔"],
        ["Ask {0}","Спросить {0}","询问 {0}","詢問 {0}"],
        ["Reports from the worker and the reviewer will appear here.","Здесь появятся отчёты исполнителя и проверяющего.","执行者和审查者的报告将显示在这里。","執行者和審查者的報告會顯示在這裡。"],
        ["Task","Задача","任务","工作"],
        ["No questions are waiting for an answer.","Нет вопросов, ожидающих ответа.","没有等待答复的问题。","沒有等待回覆的問題。"],
        ["Choose an option or type your own answer","Выберите вариант или напишите свой ответ","选择一个选项或输入您的答复","選擇一個選項或輸入您的回覆"],

        ["Advice","Консультация","咨询","諮詢"],
        ["Review","Проверка","审查","審查"],
        ["Work","Выполнение","执行","執行"],
        ["You","Вы","您","您"],
        ["Advice requested from {0}","Запрошен совет у {0}","已请求 {0} 提供建议","已請求 {0} 提供建議"],
        ["Choose the root folder of a local Git project.","Выберите корень локального проекта Git.","请选择本地 Git 项目的根文件夹。","請選擇本機 Git 專案的根資料夾。"],
        ["Choose who starts and describe the task in up to 12,000 characters.","Нужны исполнитель и описание задачи до 12 000 символов.","请选择执行者，并用不超过 12,000 个字符描述任务。","請選擇執行者，並以不超過 12,000 個字元描述工作。"],
        ["Wrong worker.","Неверный исполнитель.","执行者无效。","執行者無效。"],
        ["Could not read the state of the task.","Не удалось прочесть состояние задачи.","无法读取任务状态。","無法讀取工作狀態。"],
        ["Git could not list the files.","Git не смог получить список файлов.","Git 无法列出文件。","Git 無法列出檔案。"],
        ["The project contains a link, so the snapshot was stopped: {0}","Ссылка в проекте, снимок остановлен: {0}","项目中包含链接，快照已停止：{0}","專案中包含連結，快照已停止：{0}"],
        ["The project is larger than 1 GB. The snapshot was stopped.","Проект больше 1 ГБ. Снимок остановлен.","项目超过 1 GB。快照已停止。","專案超過 1 GB。快照已停止。"],
        ["Snapshot {0} · files {1} · changed {2}","Снимок {0} · файлов {1} · изменено {2}","快照 {0} · 文件 {1} · 已更改 {2}","快照 {0} · 檔案 {1} · 已變更 {2}"],

        ["{0} was not found","Не найден {0}","未找到 {0}","找不到 {0}"],
        ["The reset time is unknown. Retrying every 30 minutes.","Время сброса неизвестно. Повтор каждые 30 минут.","重置时间未知。每 30 分钟重试一次。","重設時間未知。每 30 分鐘重試一次。"],
        ["Retry after {0}","Повтор после {0}","{0} 之后重试","{0} 之後重試"],
        ["The CLI exited with code {0}.","CLI завершился с кодом {0}.","CLI 已退出，代码 {0}。","CLI 已結束，代碼 {0}。"],
        ["The report has no clear verdict.","Нет однозначного отчёта.","报告没有明确结论。","報告沒有明確結論。"],
        ["hidden","скрыто","已隐藏","已隱藏"],
        ["Could not confirm that all processes stopped. The handover was cancelled.","Не подтверждена остановка дерева процессов. Передача отменена.","无法确认所有进程已停止。交接已取消。","無法確認所有處理程序已停止。交接已取消。"],

        ["Git project folder","Папка проекта Git","Git 项目文件夹","Git 專案資料夾"],
        ["Project folder","Папка проекта","项目文件夹","專案資料夾"],
        ["What should be done, and how can the result be checked?","Что нужно сделать и как проверить результат?","需要做什么？如何检查结果？","需要做什麼？如何檢查結果？"],
        ["Who starts","Первый исполнитель","由谁开始","由誰開始"],
        ["Project","Проект","项目","專案"],
        ["Browse…","Выбрать…","浏览…","瀏覽…"],
        ["Shared task","Общая задача","共同任务","共同工作"],
        ["Starts with","Начинает","开始者","開始者"],
        ["Start","Запустить","开始","開始"],
        ["Pause","Пауза","暂停","暫停"],
        ["Stop","Остановить","停止","停止"],
        ["New task","Новая задача","新任务","新工作"],
        ["Open folder","Открыть папку","打开文件夹","開啟資料夾"],
        ["Retry now","Повторить сейчас","立即重试","立即重試"],
        ["Continue","Продолжить","继续","繼續"],
        ["Automatic retry is off until you continue.","Автоматический повтор отключён до продолжения.","在您继续之前，自动重试已关闭。","在您繼續之前，自動重試已關閉。"],
        ["The run was interrupted. Check the actual changes before continuing.","Прерванный запуск. Проверь фактические изменения перед продолжением.","运行被中断。继续之前请检查实际更改。","執行被中斷。繼續之前請檢查實際變更。"],
        ["Restored after an interruption. Waiting for you to continue.","Восстановлено после прерывания. Ожидается продолжение.","中断后已恢复。等待您继续。","中斷後已恢復。等待您繼續。"],
        ["The new task was refused. Finish or stop the current one.","Новая задача отклонена. Завершите или остановите текущую.","新任务被拒绝。请先完成或停止当前任务。","新工作被拒絕。請先完成或停止目前的工作。"],
        ["{0} handed over a task. {1} is working. Then {0} will review it.","{0} передал задачу. Работает {1}. После отчёта проверит {0}.","{0} 交出了任务。{1} 正在执行，之后由 {0} 审查。","{0} 交出了工作。{1} 正在執行，之後由 {0} 審查。"],
        ["Shared task received. {0} starts.","Получена общая задача. Начинает {0}","已收到共同任务。由 {0} 开始。","已收到共同工作。由 {0} 開始。"],
        ["Task started. {0} goes first.","Задача начата. Первый исполнитель — {0}","任务已开始。{0} 先执行。","工作已開始。{0} 先執行。"],
        ["Stopped by the user.","Остановлено пользователем.","已由用户停止。","已由使用者停止。"],
        ["Stopping…","Останавливаем…","正在停止…","正在停止…"],
        ["One agent works, then the other reviews independently","Сначала исполнитель, затем независимая проверка","一个代理执行，另一个独立审查","一個代理執行，另一個獨立審查"],
        ["Runs {0} of 12","Запусков {0} из 12","运行 {0}/12","執行 {0}/12"],
        ["Corrections {0} of 2","Исправлений {0} из 2","修正 {0}/2","修正 {0}/2"],
        ["actions {0}","действий {0}","操作 {0}","操作 {0}"],
        ["limit · {0}","лимит · {0}","额度 · {0}","額度 · {0}"],
        ["time unknown","срок неизвестен","时间未知","時間未知"],
        ["working","работает","工作中","工作中"],
        ["waiting","ожидает","等待中","等待中"],
        ["Choose an option, type your own answer, or ask the partner for advice. An answer does not change what the programs are allowed to do.","Выберите вариант, введите свой ответ или попросите совета у напарника. Ответ не меняет права программ.","选择一个选项、输入答复或向搭档征求建议。答复不会改变程序的权限。","選擇一個選項、輸入回覆或向搭檔徵求建議。回覆不會改變程式的權限。"],
        ["If the reset time is known, the work continues by itself. Otherwise it retries every 30 minutes. Retry now tries at once.","Если срок известен, работа продолжится сама. Иначе попытка каждые 30 минут. «Повторить сейчас» запускает её сразу.","如果已知重置时间，工作会自动继续；否则每 30 分钟重试一次。“立即重试”会马上尝试。","如果已知重設時間，工作會自動繼續；否則每 30 分鐘重試一次。「立即重試」會馬上嘗試。"],
        ["The second agent accepted the result. The reports and snapshots are in the task folder.","Второй агент принял результат. Отчёты и снимки сохранены в папке задачи.","第二个代理已接受结果。报告和快照保存在任务文件夹中。","第二個代理已接受結果。報告和快照儲存在工作資料夾中。"],
        ["The limit of attempts is reached. Read the log before you create a new task.","Достигнут предел повторов. Изучите журнал перед созданием новой задачи.","已达到尝试次数上限。创建新任务前请查看日志。","已達到嘗試次數上限。建立新工作前請查看記錄。"],
        ["The work is paused. When you continue, the agent gets the report and the list of changed files.","Работа приостановлена. При продолжении агент получит отчёт и перечень изменённых файлов.","工作已暂停。继续后，代理会收到报告和已更改文件的列表。","工作已暫停。繼續後，代理會收到報告和已變更檔案的清單。"],
        ["A run uses the limits of your CLI accounts and edits files in the chosen project. File snapshots and the log stay on this computer.","Запуск расходует лимиты учётных записей CLI. Правки идут в выбранном проекте. Снимки файлов и журнал остаются на этом компьютере.","运行会消耗您的 CLI 账户额度，并修改所选项目中的文件。文件快照和日志保存在本机。","執行會消耗您的 CLI 帳戶額度，並修改所選專案中的檔案。檔案快照和記錄儲存在本機。"],
        ["The result was sent to the Codex chat.","Итог отправлен в чат Codex.","结果已发送到 Codex 聊天。","結果已傳送到 Codex 聊天。"],
        ["Could not send the result to the Codex chat. It is available in this window.","Не удалось отправить итог в чат Codex. Он доступен в этом окне.","无法将结果发送到 Codex 聊天。可在此窗口中查看。","無法將結果傳送到 Codex 聊天。可在此視窗中查看。"],
        ["{0} · actions finished: {1}","{0} · завершено действий {1}","{0} · 已完成操作：{1}","{0} · 已完成操作：{1}"],
        ["Files changed during the review. Review them again.","Файлы изменились во время проверки. Нужна повторная проверка.","审查期间文件发生了变化。请重新审查。","審查期間檔案發生了變化。請重新審查。"],
        ["The run took longer than 45 minutes","Превышено 45 минут","运行超过 45 分钟","執行超過 45 分鐘"],
    }.ToDictionary(r=>r[0]);
}
