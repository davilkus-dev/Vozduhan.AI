using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vozduhan.AI;

public sealed record Student(long Id, string Name);
/// <summary>MessageId 0 — not posted yet. Dirty — the message in Telegram is behind the database.</summary>
public sealed record SubmissionQueue(long Id, string Topic, DateOnly Date, bool Open, int MessageId, bool Dirty);
/// <summary>Name — null when the person is not in the list of students.</summary>
public sealed record QueueEntry(long UserId, string? Name);
/// <summary>The bot asked a person for the missing part of /addqueue and waits for an answer to Message.</summary>
public sealed record Ask(int Message, string? Topic, DateOnly? Date);

/// <summary>Students, queues and unanswered questions. Used from one loop only, so there is no locking.</summary>
public sealed class BotStore : IDisposable
{
    private readonly SqliteConnection db;

    public BotStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        db.Open();
        if (Query("SELECT 1 FROM sqlite_master WHERE name='registry_versions'", _ => 1).Count > 0)
            throw new InvalidDataException("BOT_DATA_PATH is the database of the old AI bot. Give a new file name next to it: the students are imported from it");
        Exec("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS students(id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS queues(id INTEGER PRIMARY KEY AUTOINCREMENT, topic TEXT NOT NULL, date TEXT NOT NULL,
                open INTEGER NOT NULL DEFAULT 1, message INTEGER NOT NULL DEFAULT 0, dirty INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS entries(id INTEGER PRIMARY KEY AUTOINCREMENT, queue INTEGER NOT NULL, user_id INTEGER NOT NULL, UNIQUE(queue, user_id));
            CREATE TABLE IF NOT EXISTS asks(chat INTEGER NOT NULL, actor INTEGER NOT NULL, message INTEGER NOT NULL, topic TEXT NULL, date TEXT NULL,
                PRIMARY KEY(chat, actor));
            CREATE TABLE IF NOT EXISTS editors(role TEXT PRIMARY KEY, id INTEGER NOT NULL);
            """);
    }

    private SqliteCommand Command(string sql, (string Key, object? Value)[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in args) command.Parameters.AddWithValue("$" + key, value ?? DBNull.Value);
        return command;
    }
    private int Exec(string sql, params (string Key, object? Value)[] args)
    {
        using var command = Command(sql, args);
        return command.ExecuteNonQuery();
    }
    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Key, object? Value)[] args)
    {
        using var command = Command(sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }
    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly Date(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---------- Students ----------

    public List<Student> Students() => Query("SELECT id,name FROM students", r => new Student(r.GetInt64(0), r.GetString(1)))
        .OrderBy(s => s.Name, StringComparer.Create(CultureInfo.GetCultureInfo("ru-RU"), true)).ToList();
    /// <summary>Adds a student or changes the name. Open queues are redrawn with it.</summary>
    public void SaveStudent(long id, string name)
    {
        Exec("INSERT INTO students VALUES($id,$n) ON CONFLICT(id) DO UPDATE SET name=$n", ("id", id), ("n", name));
        Redraw(id);
    }
    public string? RemoveStudent(long id)
    {
        var name = Query("DELETE FROM students WHERE id=$id RETURNING name", r => r.GetString(0), ("id", id)).FirstOrDefault();
        if (name is not null) Redraw(id);
        return name;
    }
    private void Redraw(long user) =>
        Exec("UPDATE queues SET dirty=1 WHERE open=1 AND id IN (SELECT queue FROM entries WHERE user_id=$u)", ("u", user));
    /// <summary>People who have joined a queue but are not in the list: this is where an editor takes their IDs.</summary>
    public List<long> Unknown() => Query("SELECT DISTINCT user_id FROM entries WHERE user_id NOT IN (SELECT id FROM students) ORDER BY user_id", r => r.GetInt64(0));

    /// <summary>
    /// The first start: takes active students and the IDs of the developer and the head from the database of the old bot (read only).
    /// Null — already done or there is no old database.
    /// </summary>
    public int? ImportOld(string oldPath)
    {
        var version = Query("PRAGMA user_version", r => r.GetInt32(0))[0]; // 1 — students were imported before editors were
        if (version >= 2) return null;
        int? count = null;
        if (File.Exists(oldPath))
        {
            using var old = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = oldPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            old.Open();
            JsonDocument Read(string sql)
            {
                using var command = old.CreateCommand();
                command.CommandText = sql;
                return JsonDocument.Parse(command.ExecuteScalar() as string ?? "{}");
            }
            using var registry = Read("SELECT payload FROM registry_versions ORDER BY id DESC LIMIT 1");
            using var config = Read("SELECT value FROM kv WHERE key='registry'"); // the old bot kept its whole config there
            void SaveEditor(string role, long id) { if (id > 0) Exec("INSERT OR REPLACE INTO editors VALUES($r,$id)", ("r", role), ("id", id)); }
            SaveEditor("owner", config.RootElement.Number("ownerId"));
            count = 0;
            if (registry.RootElement.Field("members") is { ValueKind: JsonValueKind.Array } members)
                foreach (var m in members.EnumerateArray())
                    if (m.Number("userId") is > 0 and var id && m.Text("fullName") is { Length: > 0 } name && m.Field("active").ValueKind != JsonValueKind.False)
                    {
                        if (m.Text("role") == "head") SaveEditor("head", id);
                        if (version == 0) count += Exec("INSERT OR IGNORE INTO students VALUES($id,$n)", ("id", id), ("n", name));
                    }
        }
        Exec("PRAGMA user_version=2");
        return count;
    }

    /// <summary>«owner» or «head» of the old bot.</summary>
    public long? Editor(string role) => Query("SELECT id FROM editors WHERE role=$r", r => (long?)r.GetInt64(0), ("r", role)).FirstOrDefault();

    // ---------- Queues ----------

    private List<SubmissionQueue> Queues(string where, params (string Key, object? Value)[] args) =>
        Query($"SELECT id,topic,date,open,message,dirty FROM queues WHERE {where} ORDER BY date,id",
            r => new SubmissionQueue(r.GetInt64(0), r.GetString(1), Date(r.GetString(2)), r.GetBoolean(3), r.GetInt32(4), r.GetBoolean(5)), args);
    public SubmissionQueue? Queue(long id) => Queues("id=$id", ("id", id)).FirstOrDefault();
    public List<SubmissionQueue> OpenQueues() => Queues("open=1");
    public List<SubmissionQueue> DirtyQueues() => Queues("dirty=1");
    public SubmissionQueue AddQueue(string topic, DateOnly date) =>
        Queue(Query("INSERT INTO queues(topic,date) VALUES($t,$d) RETURNING id", r => r.GetInt64(0), ("t", topic), ("d", Iso(date)))[0])!;
    public void DeleteQueue(long id) => Exec("DELETE FROM entries WHERE queue=$id; DELETE FROM queues WHERE id=$id", ("id", id));
    public bool CloseQueue(long id) => Exec("UPDATE queues SET open=0,dirty=1 WHERE id=$id AND open=1", ("id", id)) == 1;
    /// <summary>Closes every queue whose day is over, however long ago.</summary>
    public int ClosePast(DateOnly today) => Exec("UPDATE queues SET open=0,dirty=1 WHERE open=1 AND date<$t", ("t", Iso(today)));
    public void Synced(long id, int message) => Exec("UPDATE queues SET message=$m,dirty=0 WHERE id=$id", ("id", id), ("m", message));

    public List<QueueEntry> Entries(long queue) => Query("SELECT user_id,name FROM entries LEFT JOIN students ON students.id=user_id WHERE queue=$q ORDER BY entries.id",
        r => new QueueEntry(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1)), ("q", queue));
    /// <summary>Puts a person at the end; false — already there.</summary>
    public bool Join(long queue, long user) => Changed(queue, Exec("INSERT OR IGNORE INTO entries(queue,user_id) VALUES($q,$u)", ("q", queue), ("u", user)));
    public bool Leave(long queue, long user) => Changed(queue, Exec("DELETE FROM entries WHERE queue=$q AND user_id=$u", ("q", queue), ("u", user)));
    private bool Changed(long queue, int rows) => rows > 0 && Exec("UPDATE queues SET dirty=1 WHERE id=$q", ("q", queue)) > 0;

    // ---------- Questions ----------

    public Ask? Asked(long chat, long actor) => Query("SELECT message,topic,date FROM asks WHERE chat=$c AND actor=$a",
        r => new Ask(r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : Date(r.GetString(2))), ("c", chat), ("a", actor)).FirstOrDefault();
    public void SaveAsk(long chat, long actor, Ask ask) => Exec("INSERT OR REPLACE INTO asks VALUES($c,$a,$m,$t,$d)",
        ("c", chat), ("a", actor), ("m", ask.Message), ("t", ask.Topic), ("d", ask.Date is { } d ? Iso(d) : null));
    public void ForgetAsk(long chat, long actor) => Exec("DELETE FROM asks WHERE chat=$c AND actor=$a", ("c", chat), ("a", actor));

    public void Dispose() => db.Dispose();
}
