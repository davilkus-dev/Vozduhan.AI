using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Vozduhan.AI;

// Runs the bot against a fake Telegram and temporary databases. No network.
const long Owner = 1, Head = 2, Ann = 10, Bob = 11, Group = -1001234567890;
const int QueueTopic = 30, Chat = 7;
var temp = Directory.CreateTempSubdirectory("queues-").FullName;
var passed = 0;
var noon = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero); // Sunday, 12:00 in Moscow

void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
async Task Check(string name, Func<Task> test)
{
    try { await test(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception e) { Console.WriteLine($"FAIL {name}: {e.Message}"); Environment.ExitCode = 1; }
}
Bot Make(string name) => new(Path.Combine(temp, name + ".db"), noon);

try
{
    await Check("dates in many formats, the rest is the topic", () =>
    {
        var today = new DateOnly(2026, 12, 20);
        (string Text, string Date, string Topic)[] good =
        [
            ("Сдача сиаод 24.12.2026", "2026-12-24", "Сдача сиаод"), ("24.12.2026 Сдача сиаод", "2026-12-24", "Сдача сиаод"),
            ("Сдача сиаод 24.12.26", "2026-12-24", "Сдача сиаод"), ("Сдача сиаод на 24.12", "2026-12-24", "Сдача сиаод"),
            ("Сдача сиаод, 2026-12-24", "2026-12-24", "Сдача сиаод"), ("24/12/2026", "2026-12-24", ""), ("24-12-2026", "2026-12-24", ""),
            ("24/12", "2026-12-24", ""), ("Матан 24 декабря", "2026-12-24", "Матан"), ("Матан 24-го декабря 2026 года", "2026-12-24", "Матан"),
            ("Матан 24 ДЕК", "2026-12-24", "Матан"), ("24th december", "2026-12-24", ""), ("Java on 24th of December", "2026-12-24", "Java"),
            ("December 24th, 2026 Java", "2026-12-24", "Java"), ("dec 24", "2026-12-24", ""), ("5 мая 2027", "2027-05-05", ""), ("21st May 2027", "2027-05-21", ""),
            ("Матан завтра", "2026-12-21", "Матан"), ("сегодня", "2026-12-20", ""), ("послезавтра физика", "2026-12-22", "физика"),
            ("Физика в пятницу", "2026-12-25", "Физика"), ("Физика в воскресенье", "2026-12-27", "Физика"), ("в понедельник", "2026-12-21", ""),
            ("Матан 24-го", "2026-12-24", "Матан"), ("Матан 5 числа", "2027-01-05", "Матан"), ("Матан 15 января", "2027-01-15", "Матан"),
            ("Сиаод лаба 2.1 24.12", "2026-12-24", "Сиаод лаба 2.1"), ("24.12 сиаод лаба 2.1", "2026-12-24", "сиаод лаба 2.1"),
            ("Сиаод лаба 2.1 завтра", "2026-12-21", "Сиаод лаба 2.1"), ("Практика №11 24.12", "2026-12-24", "Практика №11"),
            ("Лабы 5-6 25 декабря", "2026-12-25", "Лабы 5-6"), ("20.12.2026", "2026-12-20", ""), ("5.1", "2027-01-05", ""),
            ("Сдача\nсиаод\n24.12", "2026-12-24", "Сдача сиаод"), ("Сдача в 18.30 в пятницу", "2026-12-25", "Сдача в 18.30"), ("Сдача в пятницу 25.12", "2026-12-25", "Сдача в пятницу"), ("Декабрьская сдача 24.12", "2026-12-24", "Декабрьская сдача")
        ];
        foreach (var (text, date, rest) in good)
        {
            var p = DateParser.Parse(text, today);
            Assert(p.Date?.ToString("yyyy-MM-dd") == date && p.Rest == rest, $"«{text}» → {p}");
        }
        (string Text, DateProblem Problem, string Topic)[] bad =
        [
            ("Сдача сиаод", DateProblem.Missing, "Сдача сиаод"), ("", DateProblem.Missing, ""), ("Сдача 12 дикабря", DateProblem.Missing, "Сдача"), ("Сдача на 12th decmber 2026", DateProblem.Missing, "Сдача"), ("Лаба 12 физика", DateProblem.Missing, "Лаба 12 физика"),
            ("Лабы 5-6", DateProblem.Missing, "Лабы 5-6"), ("Практика 11", DateProblem.Missing, "Практика 11"), ("Маяковский 5", DateProblem.Missing, "Маяковский 5"),
            ("Сдача 32.12.2026", DateProblem.Invalid, "Сдача"), ("Сдача 31 ноября", DateProblem.Invalid, "Сдача"), ("Сдача 24.13", DateProblem.Invalid, "Сдача"),
            ("Сдача 31st november", DateProblem.Invalid, "Сдача"), ("Сдача 19-го декабря", DateProblem.Past, "Сдача"), ("Сдача 24-го дикабря", DateProblem.Missing, "Сдача"), ("Сдача 19.12", DateProblem.Past, "Сдача"), ("Сдача 19.12.2026", DateProblem.Past, "Сдача"), ("Сдача 24.12.2062", DateProblem.TooFar, "Сдача")
        ];
        foreach (var (text, problem, rest) in bad)
        {
            var p = DateParser.Parse(text, today);
            Assert(p.Date is null && p.Problem == problem && p.Rest == rest, $"«{text}» → {p}");
        }
        return Task.CompletedTask;
    });

    await Check("anyone opens a queue by a command or a mention; it goes to the queue topic", async () =>
    {
        using var b = Make("open");
        await b.Say(Ann, "/addqueue Сдача сиаод 24.12.2026");
        var post = b.Sent("sendMessage")[0];
        Assert(post.Number("chat_id") == Group && post.Number("message_thread_id") == QueueTopic, "Wrong topic");
        Assert(post.Text("text")!.Contains("<b>Сдача сиаод</b>") && post.Text("text")!.Contains("чт, 24.12.2026") && post.Text("text")!.Contains("10. ———"), post.Text("text")!);
        Assert(post.GetRawText().Contains("q:join:1") && post.GetRawText().Contains("q:leave:1"), "No buttons");
        var reply = b.Sent("sendMessage")[1];
        Assert(reply.Number("message_thread_id") == Chat && reply.Text("text")!.Contains("https://t.me/c/1234567890/30/"), "No confirmation: " + reply);
        await b.Say(Bob, "@Queue_Bot Матан 25 декабря");
        await b.Say(Bob, "Java завтра @queue_bot", topic: 0);
        await b.Say(Bob, "/queue@queue_bot Физика 12th january");
        Assert(b.Store.OpenQueues().Select(q => q.Topic).SequenceEqual(["Java", "Сдача сиаод", "Матан", "Физика"]), "Not opened");
        await b.Say(Bob, "/addqueue сдача СИАОД 24.12");
        Assert(b.Store.OpenQueues().Count == 4 && b.LastText.Contains("уже открыта"), "Duplicate");
        await b.Say(Bob, "/addqueue@other_bot Чужое 24.12");
        await b.Say(Bob, "привет, сдаём 24.12");
        await b.Say(Bob, "@queue_bot2 Чужое 24.12");
        await b.Say(Bob, "/list"); await b.Say(Bob, "/add 5 Хакер Х"); await b.Say(Owner, "/remove 5");
        Assert(b.Store.OpenQueues().Count == 4 && b.LastText.Contains("уже открыта") && b.Store.Students().Count == 0, "Reacted to foreign text");
    });

    await Check("asks again for the date and the topic until both are clear", async () =>
    {
        using var b = Make("ask");
        await b.Say(Ann, "/addqueue Сдача сиаод 12 дикабря");
        var ask = b.Sent("sendMessage")[^1];
        Assert(ask.Text("text")!.Contains("Не понял дату") && ask.Field("reply_markup").Flag("force_reply") && ask.Field("reply_parameters").Number("message_id") > 0, "Not asked: " + ask);
        var question = b.LastMessage;
        await b.Say(Bob, "24.12", reply: question);
        await b.Say(Ann, "24.12");
        Assert(b.Store.OpenQueues().Count == 0, "Took somebody else's words for the answer");
        await b.Say(Ann, "19 декабря", reply: question);
        Assert(b.LastText.Contains("уже прошла"), b.LastText);
        await b.Say(Ann, "24 декабря", reply: b.LastMessage);
        Assert(b.Store.OpenQueues() is [{ Topic: "Сдача сиаод", Date.Day: 24 }], "Not opened after the answer");

        await b.Say(Ann, "/addqueue 25.12");
        Assert(b.LastText.Contains("Что сдаём"), b.LastText);
        await b.Say(Ann, "Сиаод лаба 2.1", reply: b.LastMessage);
        Assert(b.Store.OpenQueues()[^1] is { Topic: "Сиаод лаба 2.1", Date.Day: 25 }, "The topic was not taken as is");

        await b.Say(Ann, "@queue_bot");
        await b.Say(Ann, "Физика", reply: b.LastMessage);
        Assert(b.LastText.Contains("«Физика»"), b.LastText);
        await b.Say(Ann, "@queue_bot завтра", reply: b.LastMessage);
        Assert(b.Store.OpenQueues()[0] is { Topic: "Физика", Date.Day: 21 }, "Both parts in turn");
    });

    await Check("a question survives a restart", async () =>
    {
        int question;
        using (var b = Make("restart")) { await b.Say(Ann, "/addqueue Матан"); question = b.LastMessage; }
        using (var b = Make("restart")) { await b.Say(Ann, "24.12", reply: question); Assert(b.Store.OpenQueues().Count == 1, "Forgotten"); }
    });

    await Check("students join and leave; an unknown one has no name until an editor adds it", async () =>
    {
        using var b = Make("join");
        b.Store.SaveStudent(Ann, "Анна <Иванова>");
        await b.Say(Ann, "/addqueue Матан 24.12");
        var post = b.Store.OpenQueues()[0].MessageId;
        await b.Press(Ann, "q:join:1", post); await b.Press(Bob, "q:join:1", post); await b.Press(Bob, "q:join:1", post);
        Assert(b.Sent("answerCallbackQuery").Select(x => x.Text("text")![..12]).SequenceEqual(["Записал: ты ", "Записал: ты ", "Ты уже в оче"]), "Toasts");
        Assert(b.Sent("editMessageText").Count == 0, "Edited before the batch ended");
        await b.Worker.Tend(default); await b.Worker.Tend(default);
        var text = b.Sent("editMessageText").Single().Text("text")!;
        Assert(text.Contains("🥇 Анна &lt;Иванова&gt;") && text.Contains("🥈 <a href=\"tg://user?id=11\">Без имени</a>") && text.Contains("<b>2</b>"), text);
        await b.Dm(Head, "/list");
        Assert(b.LastText.Contains("/add 11"), "The unknown is not listed: " + b.LastText);
        await b.Dm(Head, "/add 11 Борисов Борис");
        await b.Press(Ann, "q:leave:1", post); await b.Press(Ann, "q:leave:1", post);
        await b.Worker.Tend(default);
        Assert(b.LastText.Contains("🥇 Борисов Борис") && !b.LastText.Contains("Анна") && b.Store.Entries(1).Count == 1, b.LastText);
        await b.Press(Bob, "queue:j:1", post);
        Assert(b.Sent("answerCallbackQuery")[^1].Text("text")!.Contains("старой версии"), "Old button");
        b.Fail = (method, _) => method == "editMessageText" ? (400, "Bad Request: message to edit not found") : null;
        await b.Press(Ann, "q:join:1", post); await b.Worker.Tend(default);
        Assert(b.Store.Queue(1) is { Dirty: false } q && q.MessageId != post, "A deleted message is not posted again");
    });

    await Check("closing by date, a choice when there are several", async () =>
    {
        using var b = Make("close");
        await b.Say(Ann, "/closequeue"); Assert(b.LastText == "Открытых очередей нет.", b.LastText);
        foreach (var q in new[] { "Матан 24.12", "Физика 24.12", "Java 25.12" }) await b.Say(Ann, "/addqueue " + q);
        await b.Say(Bob, "/removequeue 23.12"); Assert(b.LastText.Contains("нет открытых"), b.LastText);
        await b.Say(Bob, "/removequeue 25 декабря"); Assert(b.LastText.Contains("Закрыл") && !b.Store.Queue(3)!.Open, b.LastText);
        await b.Worker.Tend(default);
        var closed = b.Sent("editMessageText")[^1];
        Assert(closed.Text("text")!.Contains("Очередь закрыта") && !closed.Has("reply_markup"), "Buttons stay: " + closed);
        await b.Say(Bob, "/closequeue 24.12");
        var choice = b.Sent("sendMessage")[^1];
        Assert(choice.Text("text")!.Contains("несколько") && choice.Field("reply_markup").Field("inline_keyboard").GetArrayLength() == 2, "No choice: " + choice);
        await b.Press(Bob, "q:close:2", b.LastMessage);
        Assert(b.Store.OpenQueues() is [{ Topic: "Матан" }] && b.LastText.Contains("Физика"), "Wrong one closed");
        await b.Press(Bob, "q:join:2", 1); Assert(b.Store.Entries(2).Count == 0, "Joined a closed queue");
        await b.Say(Bob, "/closequeue матан"); Assert(b.LastText.Contains("Не понял дату") && b.Store.OpenQueues().Count == 1, b.LastText);
    });

    await Check("queues close when the day ends in Moscow, also after being offline", async () =>
    {
        using (var b = Make("midnight"))
        {
            await b.Say(Ann, "/addqueue Матан 20.12"); await b.Say(Ann, "/addqueue Физика 21.12"); await b.Say(Ann, "/addqueue Java 30.12");
            b.Now = new(2026, 12, 20, 20, 59, 0, TimeSpan.Zero); await b.Worker.Tend(default);
            Assert(b.Store.OpenQueues().Count == 3, "Closed before midnight");
            b.Now = new(2026, 12, 20, 21, 0, 0, TimeSpan.Zero);
            await b.Press(Ann, "q:join:1", 1); Assert(b.Store.Entries(1).Count == 0, "Joined after midnight");
            await b.Worker.Tend(default);
            Assert(b.Store.OpenQueues().Count == 2 && b.LastText.Contains("Очередь закрыта"), "Not closed at midnight");
        }
        using (var b = Make("midnight"))
        {
            b.Now = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);
            b.Fail = (method, _) => method == "editMessageText" ? (502, "Bad Gateway") : null;
            await b.Worker.Tend(default);
            Assert(b.Store.OpenQueues() is [{ Topic: "Java" }] && b.Store.DirtyQueues().Count == 1, "Missed closing");
            b.Fail = null; b.Now += TimeSpan.FromMinutes(2); await b.Worker.Tend(default);
            Assert(b.Store.DirtyQueues().Count == 0 && b.LastText.Contains("Физика"), "The message is not retried");
        }
    });

    await Check("only the bot writes in the queue topic", async () =>
    {
        using var b = Make("moderation");
        await b.Say(Ann, "привет", topic: QueueTopic); await b.Say(Owner, "/addqueue Матан 24.12", topic: QueueTopic);
        Assert(b.Sent("deleteMessage").Count == 2 && b.Store.OpenQueues().Count == 0 && b.Sent("sendMessage").Count == 0, "Not deleted");
        await b.Say(Ann, "привет"); await b.Say(Ann, "привет", topic: 0);
        Assert(b.Sent("deleteMessage").Count == 2, "Deleted in another topic");
        b.Fail = (method, _) => method == "deleteMessage" ? (400, "Bad Request: message can't be deleted") : null;
        await b.Say(Ann, "1", topic: QueueTopic); await b.Say(Ann, "2", topic: QueueTopic);
        Assert(b.Sent("sendMessage").Single().Number("chat_id") == Owner, "The developer is warned once");
    });

    await Check("DM works only for the developer and the head", async () =>
    {
        using var b = Make("dm");
        await b.Dm(Ann, "/list"); await b.Dm(Ann, "/addqueue Матан 24.12"); await b.Dm(Ann, "/add 5 Хакер");
        await b.Press(Ann, "q:join:1", 1, chat: Ann);
        Assert(b.Calls.Count == 0 && b.Store.Students().Count == 0, "Answered a stranger");
        await b.Dm(Owner, "/add 10 Яшин Яков\n11 Антонов Антон\nмусор\n-5 Минус");
        Assert(b.Store.Students().Select(s => s.Name).SequenceEqual(["Антонов Антон", "Яшин Яков"]) && b.LastText.Contains("2 чел.") && b.LastText.Contains("мусор"), b.LastText);
        await b.Dm(Head, "/add 10 Яшин Яков Ильич"); await b.Dm(Head, "/remove 11"); await b.Dm(Head, "/remove 11");
        Assert(b.Store.Students() is [{ Name: "Яшин Яков Ильич" }] && b.LastText.Contains("нет в списке"), "Edit");
        await b.Dm(Head, "/addqueue Матан");
        await b.Dm(Head, "24.12"); // no need to press «reply» in DM
        Assert(b.Store.OpenQueues().Count == 1 && b.Sent("sendMessage")[^2].Number("message_thread_id") == QueueTopic, "Queue from DM");
        await b.Dm(Head, "/closequeue");
        await b.Press(Head, "q:close:1", b.LastMessage, chat: Head);
        Assert(b.Store.OpenQueues().Count == 0, "Close from DM");
        await b.Dm(Owner, "привет"); Assert(b.LastText.Contains("/addqueue"), "Help");
    });

    await Check("foreign chats are ignored and left", async () =>
    {
        using var b = Make("foreign");
        await b.Say(Owner, "/addqueue Матан 24.12", chat: -100999);
        await b.Press(Owner, "q:join:1", 1, chat: -100999);
        Assert(b.Calls.Count == 0, "Answered in a foreign chat");
        object Added(long chat, string type, string status) => new { my_chat_member = new { chat = new { id = chat, type }, from = new { id = Ann }, new_chat_member = new { status } } };
        await b.Update(Added(Group, "supergroup", "administrator")); await b.Update(Added(Ann, "private", "member")); await b.Update(Added(-100999, "supergroup", "left"));
        Assert(b.Calls.Count == 0, "Left its own chat");
        await b.Update(Added(-100999, "supergroup", "member"));
        Assert(b.Sent("leaveChat").Single().Number("chat_id") == -100999, "Stayed");
    });

    await Check("a queue that can't be posted is not kept", async () =>
    {
        using var b = Make("nopost");
        b.Fail = (method, data) => method == "sendMessage" && data.Number("message_thread_id") == QueueTopic ? (400, "Bad Request: message thread not found") : null;
        await b.Say(Ann, "/addqueue Матан 24.12");
        Assert(b.Store.OpenQueues().Count == 0 && b.LastText.Contains("queueTopicId"), b.LastText);
    });

    await Check("the whole loop: menus, updates in order, one edit per batch, errors do not stop it", async () =>
    {
        using var b = Make("loop");
        var batches = new Queue<object[]>([
            [new { update_id = 5, message = b.Message(Ann, "/addqueue Матан 24.12", Group, Chat, 0) }],
            [new { update_id = 6, callback_query = b.Callback(Ann, "q:join:1", 1, Group) }, new { update_id = 7, message = 5 }, new { update_id = 8, callback_query = b.Callback(Bob, "q:join:1", 1, Group) }]]);
        var offsets = new List<long>();
        b.Updates = data => { offsets.Add(data.Number("offset")); return batches.TryDequeue(out var batch) ? batch : []; };
        await b.Worker.StartAsync(default);
        for (var i = 0; i < 100 && offsets.Count < 4; i++) await Task.Delay(20);
        await b.Worker.StopAsync(default);
        Assert(offsets.Take(3).SequenceEqual([0L, 6, 9]), "Offsets " + string.Join(",", offsets.Take(4)));
        Assert(b.Sent("editMessageText").Count == 1 && b.Store.Entries(1).Count == 2, "Edits: " + b.Sent("editMessageText").Count);
        Assert(b.Sent("setMyCommands").Count == 3, "Menus");
    });

    await Check("students are taken from the database of the old bot once; it is not changed", () =>
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, "import")).FullName;
        var old = Path.Combine(dir, "vozduhan.db");
        using (var db = new SqliteConnection($"Data Source={old};Pooling=False"))
        {
            db.Open();
            using var c = db.CreateCommand();
            c.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO kv VALUES('registry','{"ownerId":77,"groupId":-100}');
                CREATE TABLE registry_versions(id INTEGER PRIMARY KEY AUTOINCREMENT, time INTEGER, actor INTEGER, source TEXT, summary TEXT, payload TEXT NOT NULL);
                INSERT INTO registry_versions(payload) VALUES('{"members":[{"userId":1,"fullName":"Старая Версия","role":"head"}]}'),
                ('{"members":[{"userId":10,"fullName":"Иванова Анна","role":"head","active":true},{"userId":11,"fullName":"Ушёл","role":"head","active":false},{"fullName":"Без ID","active":true}]}');
                """;
            c.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(old);
        using (var s = new BotStore(Path.Combine(dir, "queues.db")))
        {
            Assert(s.ImportOld(old) == 1 && s.Students() is [{ Id: 10, Name: "Иванова Анна" }], "Import");
            Assert(s.Editor("owner") == 77 && s.Editor("head") == 10, $"Editors {s.Editor("owner")}, {s.Editor("head")}");
            s.RemoveStudent(10);
            Assert(s.ImportOld(old) is null && s.Students().Count == 0, "Imported twice");
        }
        using (var s = new BotStore(Path.Combine(dir, "other.db"))) Assert(s.ImportOld(Path.Combine(dir, "none.db")) is null, "No old database");
        using (var s = new BotStore(Path.Combine(dir, "other.db"))) Assert(s.Editor("owner") is null && s.Editor("head") is null, "Invented editors");
        try { using var s = new BotStore(old); throw new Exception("The old database was opened as a new one"); } catch (InvalidDataException) { }
        Assert(before.SequenceEqual(File.ReadAllBytes(old)), "The old database changed");
        return Task.CompletedTask;
    });

    await Check("the example config and a config of the old bot load", () =>
    {
        BotConfig Load(string json) => JsonSerializer.Deserialize<BotConfig>(json, Json.Options)!;
        var c = Load("""{"ownerId":1,"groupId":-100,"chatTopicId":7,"queueTopicId":30,"model":"x","web":{"enabled":true},"members":[]}""");
        c.Validate(); Assert(c.CanEdit(1) && !c.CanEdit(0) && !c.CanEdit(5), "Rights");
        foreach (var bad in new[] { "{}", """{"ownerId":0,"groupId":-100,"queueTopicId":30}""", """{"ownerId":1,"groupId":-100}""", """{"ownerId":1,"groupId":-100,"queueTopicId":1}""", """{"ownerId":1,"groupId":5,"queueTopicId":3}""" })
            try { Load(bad).Validate(); throw new Exception("Accepted " + bad); } catch (InvalidDataException) { }
        return Task.CompletedTask;
    });
    Console.WriteLine(Environment.ExitCode == 0 ? $"All {passed} checks passed." : "Some checks FAILED.");
}
finally { SqliteConnection.ClearAllPools(); Directory.Delete(temp, true); }

/// <summary>A bot with a fake Telegram that records every call.</summary>
sealed class Bot : HttpMessageHandler, IDisposable
{
    public readonly BotStore Store;
    public readonly BotWorker Worker;
    public readonly List<(string Method, JsonElement Data)> Calls = [];
    public DateTimeOffset Now;
    public Func<string, JsonElement, (int Code, string Description)?>? Fail;
    public Func<JsonElement, object[]>? Updates;
    public int LastMessage { get; private set; }
    private static int next = 1000;

    public Bot(string path, DateTimeOffset now)
    {
        Now = now;
        Store = new(path);
        var config = new BotConfig { OwnerId = 1, HeadId = 2, GroupId = -1001234567890, QueueTopicId = 30 };
        Worker = new(config, Store, new TelegramClient(new HttpClient(this) { BaseAddress = new("https://telegram.test/") }, "token"), NullLogger<BotWorker>.Instance) { Clock = () => Now };
        Worker.Start(default).GetAwaiter().GetResult();
        Calls.Clear();
    }
    public List<JsonElement> Sent(string method) => Calls.Where(c => c.Method == method).Select(c => c.Data).ToList();
    public string LastText => Calls.Last(c => c.Method is "sendMessage" or "editMessageText").Data.Text("text")!;

    public object Message(long actor, string text, long chat, int topic, int reply) => new
    {
        message_id = ++next, text, from = new { id = actor, is_bot = false }, chat = new { id = chat, type = chat > 0 ? "private" : "supergroup" },
        message_thread_id = topic > 0 ? (int?)topic : null, is_topic_message = topic > 0 ? (bool?)true : null, reply_to_message = reply > 0 ? new { message_id = reply } : null
    };
    public object Callback(long actor, string data, int message, long chat) => new { id = "cb", from = new { id = actor }, data, message = new { message_id = message, chat = new { id = chat } } };
    public Task Update(object update) => Worker.Handle(JsonSerializer.SerializeToElement(update, Json.Options), default);
    public Task Say(long actor, string text, int topic = 7, int reply = 0, long chat = -1001234567890) => Update(new { message = Message(actor, text, chat, topic, reply) });
    public Task Dm(long actor, string text) => Update(new { message = Message(actor, text, actor, 0, 0) });
    public Task Press(long actor, string data, int message, long chat = -1001234567890) => Update(new { callback_query = Callback(actor, data, message, chat) });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var method = request.RequestUri!.Segments[^1];
        var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
        if (method == "getUpdates")
        {
            await Task.Delay(5, ct);
            return Answer(new { ok = true, result = Updates?.Invoke(data) ?? [] });
        }
        Calls.Add((method, data));
        if (Fail?.Invoke(method, data) is { } error) return Answer(new { ok = false, error_code = error.Code, description = error.Description });
        if (method == "sendMessage") LastMessage = ++next;
        return Answer(new { ok = true, result = (object)(method switch { "getMe" => new { username = "queue_bot" }, "sendMessage" => new { message_id = LastMessage }, _ => true }) });
    }
    private static HttpResponseMessage Answer(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    void IDisposable.Dispose() => Store.Dispose();
}
