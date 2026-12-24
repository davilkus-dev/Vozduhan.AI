using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vozduhan.AI;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
}

/// <summary>The whole configuration. Unknown keys are ignored, so a config of the old bot still loads.</summary>
public sealed class BotConfig
{
    /// <summary>The developer. Together with the head may use the bot in DM. Not set — taken from the old bot's database.</summary>
    public long? OwnerId { get; set; }
    /// <summary>The head of the group; 0 — nobody. Not set — taken from the old bot's database.</summary>
    public long? HeadId { get; set; }
    /// <summary>The only chat the bot works in.</summary>
    public long GroupId { get; set; }
    /// <summary>The topic with queues. Only the bot writes there: everything else is deleted.</summary>
    public int QueueTopicId { get; set; }

    public bool CanEdit(long id) => id > 0 && (id == OwnerId || id == HeadId);

    public void Validate()
    {
        if (OwnerId is <= 0) throw new InvalidDataException("Config: set ownerId (your Telegram ID)");
        if (HeadId is < 0) throw new InvalidDataException("Config: headId must be a Telegram ID or 0");
        if (GroupId >= 0) throw new InvalidDataException("Config: set groupId (a negative number)");
        // 1 is «General»: the bot deletes messages in the queue topic, so it can't be the chat itself.
        if (QueueTopicId <= 1) throw new InvalidDataException("Config: set queueTopicId (the topic for queues, not General)");
    }
}
