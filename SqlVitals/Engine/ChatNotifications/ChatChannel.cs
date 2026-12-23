namespace SqlVitals.Engine.ChatNotifications;

/// <summary>What a channel posts to: a chat service's webhook (#108), or email (#297).</summary>
public enum ChatService
{
    Slack,
    Teams,
    Email,
}

public static class ChatServices
{
    /// <summary>"Slack", "Microsoft Teams", "Email".</summary>
    public static string Name(ChatService service) => service switch
    {
        ChatService.Teams => "Microsoft Teams",
        ChatService.Email => "Email",
        _                 => "Slack",
    };
}

/// <summary>
/// A Slack or Microsoft Teams channel SqlVitals posts to through an incoming webhook (#120), or
/// people it sends email to (#297).
/// Saved inside the DPAPI-encrypted part of settings.dat, because the webhook URL is a secret:
/// anyone who has it can post to the channel.
///
/// A class rather than a record on purpose: a record's generated <see cref="object.ToString"/>
/// prints every property, and would put the URL in any log line or test message that shows it.
/// </summary>
public sealed class ChatChannel
{
    public Guid        Id         { get; set; } = Guid.NewGuid();

    /// <summary>What the user calls it, e.g. "DBA team (Teams)". Shown in Settings, the log and notifications.</summary>
    public string      Name       { get; set; } = string.Empty;

    public ChatService Service    { get; set; } = ChatService.Slack;

    /// <summary>The secret. Never logged, shown only masked unless the user asks (see <see cref="WebhookUrl.Mask"/>).</summary>
    public string      WebhookUrl { get; set; } = string.Empty;

    /// <summary>Where an email channel sends (#297), its password a secret too; null for Slack and Teams.</summary>
    public EmailSettings? Email   { get; set; }

    /// <summary>Off pauses the channel without removing it.</summary>
    public bool        Enabled    { get; set; } = true;

    /// <summary>
    /// Every monitored connection's alerts (#121), including connections added later. Off, only
    /// <see cref="ConnectionIds"/>. Missing from files written before #121, where it reads as on.
    /// </summary>
    public bool        AllConnections { get; set; } = true;

    /// <summary>The connections chosen when <see cref="AllConnections"/> is off.</summary>
    public List<Guid>  ConnectionIds  { get; set; } = new();

    /// <summary>Post critical alerts only (#121); off posts warnings and critical.</summary>
    public bool        CriticalOnly   { get; set; }

    /// <summary>
    /// Also post "Back to normal" when an alert the channel was told about ends (#123). Missing
    /// from files written before #123, where it reads as on. "Stopped monitoring" is posted
    /// either way, because it says no more updates are coming.
    /// </summary>
    public bool        PostEnds       { get; set; } = true;

    /// <summary>How often a "still watching" heartbeat is posted (#170). Missing from older files, where it reads as off.</summary>
    public HeartbeatEvery HeartbeatEvery { get; set; } = HeartbeatEvery.Off;

    /// <summary>For every N hours: one of <see cref="HeartbeatSchedule.AllowedHours"/>.</summary>
    public int         HeartbeatHours { get; set; } = 6;

    /// <summary>For daily: the local time of day.</summary>
    public TimeSpan    HeartbeatAt    { get; set; } = HeartbeatSchedule.DefaultAt;

    /// <summary>
    /// A second secret (#170): the dead man's switch URL each heartbeat also calls, or empty.
    /// Never logged or shown unmasked unless the user asks, like <see cref="WebhookUrl"/>.
    /// </summary>
    public string      HeartbeatPingUrl { get; set; } = string.Empty;

    /// <summary>The heartbeat as a schedule; <see cref="HeartbeatSchedule.IsOn"/> false when off.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HeartbeatSchedule Heartbeat => new(HeartbeatEvery, HeartbeatHours, HeartbeatAt);

    /// <summary>Whether this channel gets a connection's alerts.</summary>
    public bool Includes(Guid connectionId) => AllConnections || ConnectionIds.Contains(connectionId);

    public ChatChannel Clone()
    {
        var copy = (ChatChannel)MemberwiseClone();
        copy.ConnectionIds = new List<Guid>(ConnectionIds ?? []);
        copy.Email         = Email?.Clone();
        return copy;
    }

    /// <summary>Where it posts, without a secret: the masked URL, or the recipients and the server.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Where => Service == ChatService.Email ? Email?.ToString() ?? string.Empty : ChatNotifications.WebhookUrl.Mask(WebhookUrl);

    /// <summary>The name and where it posts, never a secret.</summary>
    public override string ToString() => $"{Name} ({ChatServices.Name(Service)}, {Where})";
}
