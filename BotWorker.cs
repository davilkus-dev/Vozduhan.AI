using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Vozduhan.AI;

/// <summary>
/// The whole bot, one loop: closes the queues of past days, brings queue messages up to date, takes the next updates.
/// Handlers only change the database; the messages of changed queues are edited once per batch of updates.
/// </summary>
public sealed partial class BotWorker(BotConfig config, BotStore store, TelegramClient telegram, ILogger<BotWorker> log) : BackgroundService
{
    public const int QueueSlots = 10, TopicMax = 200, NameMax = 100;
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly Dictionary<long, DateTimeOffset> retryAt = [];
    private DateTimeOffset nextWarning;
    private string username = "";

    /// <summary>Replaced in tests.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>Moscow is UTC+3 all year round.</summary>
    private DateOnly Today => DateOnly.FromDateTime(Clock().ToOffset(TimeSpan.FromHours(3)).DateTime);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
            try { await Start(ct); break; }
            catch (Exception e) when (!ct.IsCancellationRequested) { await Pause("Start", e, ct); }
        for (long offset = 0; !ct.IsCancellationRequested;)
            try
            {
                await Tend(ct);
                var updates = await telegram.Call("getUpdates", new { offset, timeout = store.DirtyQueues().Count > 0 ? 5 : 30,
                    allowed_updates = new[] { "message", "callback_query", "my_chat_member" } }, ct);
                foreach (var update in updates.EnumerateArray())
                {
                    offset = update.Number("update_id") + 1;
                    try { await Handle(update, ct); }
                    catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("Update {Id} failed: {Error}", offset - 1, Failure(e)); }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { await Pause("Loop", e, ct); }
    }

    private async Task Pause(string what, Exception e, CancellationToken ct)
    {
        log.LogWarning("{What} failed, retrying: {Error}", what, Failure(e));
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, (e as TelegramError)?.RetryAfter ?? 0)), ct);
    }
    /// <summary>Exceptions of HttpClient may carry the URL, and the URL carries the token.</summary>
    private static string Failure(Exception e) => e is HttpRequestException h ? $"network error, status {h.StatusCode}" : $"{e.GetType().Name}: {e.Message}";

    /// <summary>Learns the bot's name and replaces the command menus of the previous version.</summary>
    public async Task Start(CancellationToken ct)
    {
        username = (await telegram.Call("getMe", new { }, ct)).Text("username") ?? "";
        await telegram.Call("deleteWebhook", new { drop_pending_updates = false }, ct);
        object[] queues =
        [
            new { command = "addqueue", description = "Открыть очередь: тема и дата" },
            new { command = "closequeue", description = "Закрыть очередь: дата" }
        ];
        object[] students =
        [
            new { command = "list", description = "Список группы" },
            new { command = "add", description = "Добавить или переименовать: ID ФИО" },
            new { command = "remove", description = "Убрать из списка: ID" }
        ];
        foreach (var type in new[] { "default", "all_private_chats", "all_group_chats" })
            await telegram.Call("deleteMyCommands", new { scope = new { type } }, ct);
        foreach (var chat in new[] { config.GroupId, config.OwnerId ?? 0, config.HeadId ?? 0 }.Where(x => x != 0).Distinct())
            try
            {
                await telegram.Call("setMyCommands", new { commands = chat == config.GroupId ? queues : [.. queues, .. students],
                    scope = new { type = "chat", chat_id = chat } }, ct);
            }
            // The bot is not in the group yet, or the person has never written to it.
            catch (TelegramError e) when (e.Permanent) { log.LogWarning("No command menu for {Chat}: {Error}", chat, e.Description); }
        log.LogInformation("Started @{Name}; the only group is {Group}", username, config.GroupId);
    }

    /// <summary>Closes queues whose day has ended in Moscow and updates the messages that are behind.</summary>
    public async Task Tend(CancellationToken ct)
    {
        store.ClosePast(Today);
        foreach (var queue in store.DirtyQueues())
        {
            if (retryAt.TryGetValue(queue.Id, out var at) && at > Clock()) continue;
            try { await Sync(queue, ct); retryAt.Remove(queue.Id); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                retryAt[queue.Id] = Clock().AddSeconds(e is TelegramError { RetryAfter: > 0 and var wait } ? wait : 60);
                log.LogWarning("Queue {Id} is not updated: {Error}", queue.Id, Failure(e));
            }
        }
    }

    public async Task Handle(JsonElement update, CancellationToken ct)
    {
        if (update.Has("my_chat_member")) await Membership(update.Field("my_chat_member"), ct);
        else if (update.Has("callback_query")) await Press(update.Field("callback_query"), ct);
        else if (update.Has("message")) await Message(update.Field("message"), ct);
    }

    /// <summary>Added to a foreign group or channel — leaves it.</summary>
    private async Task Membership(JsonElement change, CancellationToken ct)
    {
        var chat = change.Field("chat");
        if (chat.Number("id") == config.GroupId || chat.Text("type") == "private" ||
            change.Field("new_chat_member").Text("status") is not ("member" or "administrator" or "restricted")) return;
        await telegram.Call("leaveChat", new { chat_id = chat.Number("id") }, ct);
        log.LogInformation("Left a foreign chat {Chat}", chat.Number("id"));
    }

    // ---------- Messages ----------

    /// <summary>Where to answer. Private — DM with the developer or the head.</summary>
    private sealed record Source(long Chat, int Topic, int Message, long Actor, bool Private);

    private async Task Message(JsonElement m, CancellationToken ct)
    {
        var chat = m.Field("chat").Number("id");
        var from = m.Field("from");
        var source = new Source(chat, m.TopicId(), (int)m.Number("message_id"), from.Number("id"), m.Field("chat").Text("type") == "private");
        if (source.Private ? !config.CanEdit(source.Actor) : chat != config.GroupId) return;
        if (!source.Private && source.Topic == config.QueueTopicId) { await Moderate(m, source, ct); return; }
        // Anonymous admins come as a bot, with the group itself as the sender.
        if (from.Flag("is_bot") && m.Field("sender_chat").Number("id") != chat || m.Has("forward_origin")) return;

        var text = m.Text("text") ?? m.Text("caption") ?? "";
        if (CommandPattern().Match(text) is { Success: true } command)
        {
            if (command.Groups["bot"].Success && !command.Groups["bot"].Value.Equals(username, StringComparison.OrdinalIgnoreCase)) return;
            await Command(source, command.Groups["name"].Value.ToLowerInvariant(), text[command.Length..].Trim(), ct);
            return;
        }
        var mention = username.Length == 0 ? null : new Regex($"(?<![A-Za-z0-9_])@{username}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);
        var words = mention?.Replace(text, " ") ?? text;
        // In the group an answer is a reply to the question; in DM any text is.
        if (store.Asked(chat, source.Actor) is { } ask && (source.Private || m.Field("reply_to_message").Number("message_id") == ask.Message))
            await Answer(source, ask, words, ct);
        else if (mention?.IsMatch(text) == true) await Add(source, words, ct);
        else if (source.Private) await Help(source, ct);
    }
    [GeneratedRegex(@"^/(?<name>[A-Za-z0-9_]+)(?:@(?<bot>[A-Za-z0-9_]+))?(?=\s|$)")] private static partial Regex CommandPattern();

    /// <summary>Only the bot writes in the queue topic.</summary>
    private async Task Moderate(JsonElement m, Source source, CancellationToken ct)
    {
        if (m.Field("from").Text("username") is { } name && name.Equals(username, StringComparison.OrdinalIgnoreCase)) return;
        if (ServiceFields.Any(x => m.Has(x))) return;
        try { await telegram.Delete(source.Chat, source.Message, ct); }
        catch (TelegramError e) when (e.Permanent)
        {
            log.LogWarning("Can't delete a message in the queue topic: {Error}", e.Description);
            if (nextWarning > Clock()) return;
            nextWarning = Clock().AddDays(1);
            await telegram.Send(config.OwnerId ?? 0, 0, "⚠️ Не могу удалить сообщение в теме с очередями. Проверь, что я админ с правом удалять сообщения.", ct);
        }
    }
    /// <summary>Notices of Telegram itself: some of them can't be deleted.</summary>
    private static readonly string[] ServiceFields = ["forum_topic_created", "forum_topic_edited", "forum_topic_closed", "forum_topic_reopened", "pinned_message"];

    private async Task Command(Source source, string name, string args, CancellationToken ct)
    {
        switch (name)
        {
            case "addqueue" or "queue": await Add(source, args, ct); break;
            case "closequeue" or "removequeue": await Close(source, args, ct); break;
            case "list" when source.Private: await List(source, ct); break;
            case "add" when source.Private: await AddStudents(source, args, ct); break;
            case "remove" when source.Private: await RemoveStudent(source, args, ct); break;
            default: if (source.Private) await Help(source, ct); break;
        }
    }

    private Task<int> Reply(Source source, string html, CancellationToken ct, object? markup = null) =>
        telegram.Send(source.Chat, source.Topic, html, ct, markup, source.Private ? null : source.Message);

    private Task Help(Source source, CancellationToken ct) => Reply(source, """
        <b>Очереди</b> (в группе — всем, здесь — тебе)
        /addqueue Сдача СиАОД 24.12.2026 — открыть
        /closequeue 24.12.2026 — закрыть

        <b>Список группы</b>
        /list — кто в списке и чьих имён не хватает
        /add 123456789 Иванов Иван — добавить или переименовать; можно много строк сразу
        /remove 123456789 — убрать
        """, ct);

    // ---------- Opening ----------

    private async Task Add(Source source, string text, CancellationToken ct)
    {
        store.ForgetAsk(source.Chat, source.Actor);
        var parsed = DateParser.Parse(text, Today);
        await Open(source, Topic(parsed.Rest), parsed.Date, parsed.Problem, ct);
    }

    /// <summary>The missing part of an earlier /addqueue.</summary>
    private async Task Answer(Source source, Ask ask, string text, CancellationToken ct)
    {
        var parsed = DateParser.Parse(text, Today);
        // Only the topic was asked: «лаба 2.1» is a topic, not a date. But the date kept from yesterday is asked again.
        if (ask.Date is { } known) await Open(source, Topic(DateParser.Clean(text)), known < Today ? null : known, known < Today ? DateProblem.Past : DateProblem.None, ct);
        else await Open(source, ask.Topic ?? Topic(parsed.Rest), parsed.Date, parsed.Problem, ct);
    }
    private static string? Topic(string text) => text.Length == 0 ? null : text.Length <= TopicMax ? text : text[..(TopicMax - 1)].TrimEnd() + "…";

    /// <summary>Opens a queue, or asks for what is missing.</summary>
    private async Task Open(Source source, string? topic, DateOnly? date, DateProblem problem, CancellationToken ct)
    {
        if (topic is null || date is null)
        {
            var what = topic is null ? "" : $" для «{H(topic)}»";
            var question = date is not null ? $"Что сдаём {Day(date.Value)}? Напиши тему." : problem switch
            {
                DateProblem.Past => $"Эта дата уже прошла. На какой день очередь{what}?",
                DateProblem.TooFar => $"До этой даты больше года. На какой день очередь{what}?",
                DateProblem.Invalid => $"Такой даты не бывает. На какой день очередь{what}?",
                _ when topic is null => "Что и когда сдаём? Например: Сдача СиАОД 24.12.2026",
                _ => $"Не понял дату. На какой день очередь{what}? Например: 24.12.2026 или 24 декабря"
            };
            var asked = await Reply(source, question + (source.Private ? "" : "\n<i>Ответь на это сообщение.</i>"), ct, new
            {
                force_reply = true, selective = true, input_field_placeholder = date is not null ? "Сдача СиАОД" : topic is null ? "Сдача СиАОД 24.12.2026" : "24.12.2026"
            });
            store.SaveAsk(source.Chat, source.Actor, new(asked, topic, date));
            return;
        }
        store.ForgetAsk(source.Chat, source.Actor);
        if (store.OpenQueues().FirstOrDefault(q => q.Date == date && q.Topic.Equals(topic, StringComparison.OrdinalIgnoreCase)) is { } same)
        {
            await Reply(source, $"Такая очередь уже открыта: {Link(same)}", ct);
            return;
        }
        var queue = store.AddQueue(topic, date.Value);
        try { await Sync(queue, ct); }
        catch (TelegramError e) when (e.Permanent)
        {
            store.DeleteQueue(queue.Id);
            log.LogWarning("Can't post a queue: {Error}", e.Description);
            await Reply(source, "Не получилось отправить очередь в тему. Проверь queueTopicId и что я могу там писать.", ct);
            return;
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("Queue {Id} will be posted later: {Error}", queue.Id, Failure(e)); }
        await Reply(source, $"📋 Открыл очередь: {Link(store.Queue(queue.Id)!)}", ct);
    }

    // ---------- Closing ----------

    private async Task Close(Source source, string text, CancellationToken ct)
    {
        store.ForgetAsk(source.Chat, source.Actor);
        store.ClosePast(Today);
        var open = store.OpenQueues();
        var parsed = DateParser.Parse(text, Today);
        var question = "Какую очередь закрыть?";
        if (parsed.Date is { } date)
        {
            open = open.Where(q => q.Date == date).ToList();
            if (open.Count == 0) { await Reply(source, $"На {Day(date)} нет открытых очередей.", ct); return; }
            if (open.Count == 1)
            {
                store.CloseQueue(open[0].Id);
                await Reply(source, $"🔒 Закрыл очередь: {Link(open[0])}", ct);
                return;
            }
            question = $"На {Day(date)} несколько очередей. Какую закрыть?";
        }
        else if (open.Count == 0) { await Reply(source, "Открытых очередей нет.", ct); return; }
        else if (parsed.Problem == DateProblem.Past) question = "Очереди за прошедшие дни уже закрыты. Какую закрыть?";
        else if (text.Length > 0) question = "Не понял дату. Какую очередь закрыть?";
        await Reply(source, question, ct, new
        {
            inline_keyboard = open.Take(50).Select(q => new[] { new { text = Short($"{q.Date:dd.MM} · {q.Topic}", 60), callback_data = $"q:close:{q.Id}" } }).ToArray()
        });
    }

    // ---------- Buttons ----------

    private async Task Press(JsonElement callback, CancellationToken ct)
    {
        var id = callback.Text("id") ?? "";
        var actor = callback.Field("from").Number("id");
        var message = callback.Field("message");
        var chat = message.Field("chat").Number("id");
        if (chat != config.GroupId && !(chat == actor && config.CanEdit(actor))) return;
        var parts = (callback.Text("data") ?? "").Split(':');
        if (parts is not ["q", var action, var number] || !long.TryParse(number, out var queueId))
        {
            await telegram.Toast(id, "Это кнопка старой версии бота. Открой новую очередь: /addqueue", ct);
            return;
        }
        store.ClosePast(Today);
        if (store.Queue(queueId) is not { Open: true } queue)
        {
            await telegram.Toast(id, "Очередь уже закрыта", ct);
            return;
        }
        switch (action)
        {
            case "join":
                var added = store.Join(queueId, actor);
                var entries = store.Entries(queueId);
                var place = entries.FindIndex(e => e.UserId == actor);
                await telegram.Toast(id, (added ? $"Записал: ты {place + 1}-й" : $"Ты уже в очереди: {place + 1}-й") +
                    (entries[place].Name is null ? ". Тебя нет в списке группы, поэтому запись без имени" : ""), ct);
                break;
            case "leave":
                await telegram.Toast(id, store.Leave(queueId, actor) ? "Вычеркнул, очередь сдвинулась" : "Тебя и так нет в очереди", ct);
                break;
            case "close":
                store.CloseQueue(queueId);
                await telegram.Toast(id, "Закрыл", ct);
                await telegram.Edit(chat, (int)message.Number("message_id"), $"🔒 Закрыл очередь: {Link(queue)}", ct);
                break;
        }
    }

    // ---------- The queue message ----------

    /// <summary>Posts or edits the message. A deleted message of an open queue is posted again.</summary>
    private async Task Sync(SubmissionQueue queue, CancellationToken ct)
    {
        var html = QueueHtml(queue, store.Entries(queue.Id));
        var buttons = queue.Open ? new
        {
            inline_keyboard = new[] { new[] { new { text = "✋ Записаться", callback_data = $"q:join:{queue.Id}" }, new { text = "🚪 Выйти", callback_data = $"q:leave:{queue.Id}" } } }
        } : null;
        var message = queue.MessageId;
        if (message > 0)
            try { await telegram.Edit(config.GroupId, message, html, ct, buttons); }
            catch (TelegramError e) when (e.Says("message to edit not found") || e.Says("message can't be edited")) { if (queue.Open) message = 0; }
        if (message == 0 && queue.Open) message = await telegram.Send(config.GroupId, config.QueueTopicId, html, ct, buttons);
        store.Synced(queue.Id, message);
    }

    /// <summary>What and when, numbered places (at least 10, one free place more when full), the state.</summary>
    public static string QueueHtml(SubmissionQueue queue, IReadOnlyList<QueueEntry> entries)
    {
        static string Place(int i) => i switch { 0 => "🥇", 1 => "🥈", 2 => "🥉", _ => $"{i + 1}." };
        static string Name(QueueEntry e) => e.Name is null ? $"<a href=\"tg://user?id={e.UserId}\">Без имени</a>" : H(e.Name);
        var count = queue.Open ? Math.Max(QueueSlots, entries.Count + 1) : entries.Count;
        var lines = Enumerable.Range(0, count).Select(i => i < entries.Count ? $"{Place(i)} {Name(entries[i])}" : $"{i + 1}. ———");
        return $"📋 <b>Очередь на сдачу</b>\n<b>{H(queue.Topic)}</b>\n📅 <b>{Day(queue.Date)}</b>\n\n" +
            (count == 0 ? "<i>Никто не записался.</i>" : "<blockquote>" + string.Join("\n", lines) + "</blockquote>") +
            (queue.Open ? $"\n👥 В очереди: <b>{entries.Count}</b> · запись до конца дня сдачи" : $"\n🔒 <b>Очередь закрыта</b> · записались: {entries.Count}");
    }
    /// <summary>«Topic», date — a link to the queue message when there is one.</summary>
    private string Link(SubmissionQueue queue)
    {
        var text = $"«{H(queue.Topic)}», {Day(queue.Date)}";
        var chat = config.GroupId.ToString(CultureInfo.InvariantCulture);
        return queue.MessageId > 0 && chat.StartsWith("-100") ? $"<a href=\"https://t.me/c/{chat[4..]}/{config.QueueTopicId}/{queue.MessageId}\">{text}</a>" : text;
    }
    private static string Day(DateOnly date) => date.ToString("ddd, dd.MM.yyyy", Russian).ToLowerInvariant();
    private static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
    private static string H(string text) => WebUtility.HtmlEncode(text);

    // ---------- Students: DM of the developer and the head ----------

    private async Task List(Source source, CancellationToken ct)
    {
        var students = store.Students();
        var lines = students.Select((s, i) => $"{i + 1}. {H(s.Name)} — <code>{s.Id}</code>").ToList();
        lines.Insert(0, students.Count == 0 ? "Список пуст. Добавить: /add 123456789 Иванов Иван" : $"<b>В списке: {students.Count}</b>");
        if (store.Unknown() is { Count: > 0 } unknown)
        {
            lines.Add("\n<b>Записывались в очередь, но без имени:</b>");
            lines.AddRange(unknown.Select(id => $"<a href=\"tg://user?id={id}\">профиль</a> — <code>/add {id}</code> ФИО"));
        }
        foreach (var part in lines.Chunk(40)) await Reply(source, string.Join("\n", part), ct);
    }

    private async Task AddStudents(Source source, string args, CancellationToken ct)
    {
        var done = new List<string>();
        var wrong = new List<string>();
        foreach (var line in args.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split((char[]?)null, 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 && parts[1].Length <= NameMax)
            {
                store.SaveStudent(id, parts[1]);
                done.Add(parts[1]);
            }
            else wrong.Add(line);
        }
        if (done.Count + wrong.Count == 0) { await Reply(source, "Напиши ID и ФИО: /add 123456789 Иванов Иван", ct); return; }
        await Reply(source, string.Join("\n", new[]
        {
            done.Count == 0 ? null : done.Count == 1 ? $"✅ Сохранил: {H(done[0])}" : $"✅ Сохранил: {done.Count} чел.",
            wrong.Count == 0 ? null : "Не понял (нужно «ID ФИО»):\n" + H(Short(string.Join("\n", wrong), 1000))
        }.OfType<string>()), ct);
    }

    private async Task RemoveStudent(Source source, string args, CancellationToken ct) => await Reply(source,
        !long.TryParse(args, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? "Напиши ID: /remove 123456789. Все ID — в /list"
        : store.RemoveStudent(id) is { } name ? $"🗑 Убрал: {H(name)}" : "Такого ID нет в списке.", ct);
}
