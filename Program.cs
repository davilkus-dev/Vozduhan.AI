using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vozduhan.AI;

var token = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN") ?? "";
var telegram = new TelegramClient(new HttpClient { BaseAddress = new Uri("https://api.telegram.org/"), Timeout = TimeSpan.FromSeconds(65) }, token);
if (args.Contains("--discover"))
{
    if (token.Length == 0) throw new InvalidOperationException("TELEGRAM_BOT_TOKEN is missing");
    Console.WriteLine("Prints IDs of incoming messages, without texts. Stop the service first. Ctrl+C to exit.");
    for (long offset = 0; ;)
        foreach (var u in (await telegram.Call("getUpdates", new { offset, timeout = 30, allowed_updates = new[] { "message" } }, CancellationToken.None)).EnumerateArray())
        {
            var m = u.Field("message");
            Console.WriteLine($"userId={m.Field("from").Number("id")} chatId={m.Field("chat").Number("id")} topicId={m.TopicId()}");
            offset = u.Number("update_id") + 1;
        }
}
var configPath = Environment.GetEnvironmentVariable("BOT_CONFIG_PATH") ?? "config/bot.json";
if (!File.Exists(configPath)) throw new InvalidOperationException($"No config at {configPath}: copy config/bot.example.json there and set real IDs");
var config = JsonSerializer.Deserialize<BotConfig>(File.ReadAllText(configPath), Json.Options) ?? throw new InvalidDataException("Empty config");
config.Validate();
if (args.Contains("--validate-config")) { Console.WriteLine("Configuration is valid."); return; }
if (token.Length == 0) throw new InvalidOperationException("TELEGRAM_BOT_TOKEN is missing");

var dataPath = Environment.GetEnvironmentVariable("BOT_DATA_PATH") is { Length: > 0 } path ? path : "data/queues.db";
using var store = new BotStore(dataPath);
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(config);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton(telegram);
builder.Services.AddHostedService<BotWorker>();
using var host = builder.Build();
var log = host.Services.GetRequiredService<ILogger<BotStore>>();
var oldPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dataPath))!, "vozduhan.db");
try { if (store.ImportOld(oldPath) is { } count) log.LogInformation("Imported {Count} students and the editors from {Path}", count, oldPath); }
catch (Exception e) { log.LogWarning(e, "Nothing was imported from {Path}; trying again at the next start", oldPath); }
config.OwnerId ??= store.Editor("owner") ?? throw new InvalidDataException("Config: set ownerId (your Telegram ID)");
config.HeadId ??= store.Editor("head") ?? 0;
log.LogInformation("Developer: {Owner}; head: {Head}", config.OwnerId, config.HeadId);
await host.RunAsync();
