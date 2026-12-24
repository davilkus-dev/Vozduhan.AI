using System.Net.Http.Json;
using System.Text.Json;

namespace Vozduhan.AI;

public static class Fields
{
    public static JsonElement Field(this JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) ? v : default;
    public static string? Text(this JsonElement e, string key) => e.Field(key).ValueKind == JsonValueKind.String ? e.Field(key).GetString() : null;
    public static long Number(this JsonElement e, string key) => e.Field(key) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) ? n : 0;
    public static bool Flag(this JsonElement e, string key) => e.Field(key).ValueKind == JsonValueKind.True;
    public static bool Has(this JsonElement e, string key) => e.Field(key).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    /// <summary>The forum topic of a message; 0 — General (or not a forum).</summary>
    public static int TopicId(this JsonElement message) => message.Flag("is_topic_message") ? (int)message.Number("message_thread_id") : 0;
}

public sealed class TelegramError(string method, int code, string description, int retryAfter = 0)
    : Exception($"Telegram {method}: {code} {description}")
{
    public int Code { get; } = code;
    public string Description { get; } = description;
    public int RetryAfter { get; } = retryAfter;
    /// <summary>Repeating the same request can't help: wrong topic, no rights, the message is gone.</summary>
    public bool Permanent => Code is 400 or 403;
    public bool Says(string text) => Description.Contains(text, StringComparison.OrdinalIgnoreCase);
}

public sealed class TelegramClient(HttpClient http, string token)
{
    public async Task<JsonElement> Call(string method, object data, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(method == "getUpdates" ? 60 : 20));
        using var response = await http.PostAsJsonAsync($"./bot{token}/{method}", data, Json.Options, timeout.Token);
        JsonDocument document;
        try { document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token); }
        catch (JsonException) { throw new TelegramError(method, response.IsSuccessStatusCode ? 502 : (int)response.StatusCode, "The answer is not JSON"); }
        using (document)
        {
            var root = document.RootElement;
            if (root.Flag("ok")) return root.Field("result").Clone();
            throw new TelegramError(method, (int)root.Number("error_code"), root.Text("description") ?? "Unknown error",
                (int)root.Field("parameters").Number("retry_after"));
        }
    }

    /// <summary>Sends HTML text; returns the message ID.</summary>
    public async Task<int> Send(long chat, int topic, string html, CancellationToken ct, object? markup = null, int? reply = null) =>
        (int)(await Call("sendMessage", new
        {
            chat_id = chat, message_thread_id = topic > 0 ? (int?)topic : null, text = html, parse_mode = "HTML", reply_markup = markup,
            reply_parameters = reply is null ? null : new { message_id = reply.Value, allow_sending_without_reply = true },
            link_preview_options = new { is_disabled = true }
        }, ct)).Number("message_id");

    public async Task Edit(long chat, int message, string html, CancellationToken ct, object? markup = null)
    {
        try
        {
            await Call("editMessageText", new { chat_id = chat, message_id = message, text = html, parse_mode = "HTML", reply_markup = markup,
                link_preview_options = new { is_disabled = true } }, ct);
        }
        catch (TelegramError e) when (e.Says("message is not modified")) { }
    }

    public async Task Delete(long chat, int message, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
            try { await Call("deleteMessage", new { chat_id = chat, message_id = message }, ct); return; }
            catch (TelegramError e) when (e.Says("message to delete not found")) { return; }
            catch (Exception e) when (attempt < 3 && !ct.IsCancellationRequested && e is not TelegramError { Permanent: true })
            { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp((e as TelegramError)?.RetryAfter ?? 1, 1, 10)), ct); }
    }

    /// <summary>The toast after a button press. An old press can't be answered any more — that is fine.</summary>
    public async Task Toast(string callback, string text, CancellationToken ct)
    {
        try { await Call("answerCallbackQuery", new { callback_query_id = callback, text }, ct); }
        catch (TelegramError e) when (e.Code == 400) { }
    }
}
