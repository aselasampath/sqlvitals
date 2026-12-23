using System.Net.Mail;

namespace SqlVitals.Engine.ChatNotifications;

/// <summary>How the connection to an email server is encrypted (#297).</summary>
public enum EmailEncryption
{
    /// <summary>Starts in the clear and turns encrypted before anything is said (STARTTLS, usually port 587). Never sent when the server can't.</summary>
    StartTls,

    /// <summary>Encrypted from the first byte (usually port 465).</summary>
    Tls,

    /// <summary>Not encrypted: for a relay inside the network that asks for no sign-in.</summary>
    None,
}

/// <summary>Whether an email channel's settings can be saved: an error that blocks it, with the field it's about, or a warning that doesn't.</summary>
public sealed record EmailSettingsCheck(string? Error, string? Field, string? Warning)
{
    public bool IsValid => Error is null;
}

/// <summary>
/// Where an email channel sends (#297). The password is a secret, kept as a webhook URL is:
/// inside the DPAPI-encrypted part of settings.dat, and protected by itself in the collector's
/// settings. A class, not a record: a record's generated <see cref="object.ToString"/> would
/// print it.
/// </summary>
public sealed class EmailSettings
{
    public const int DefaultPort   = 587;
    public const int MaxRecipients = 50;

    public string          Host       { get; set; } = string.Empty;
    public int             Port       { get; set; } = DefaultPort;
    public EmailEncryption Encryption { get; set; } = EmailEncryption.StartTls;
    public string          From       { get; set; } = string.Empty;
    public List<string>    To         { get; set; } = [];

    /// <summary>Empty for a relay that asks for no sign-in.</summary>
    public string          UserName   { get; set; } = string.Empty;

    /// <summary>The secret. Never logged, shown or put in an error.</summary>
    public string          Password   { get; set; } = string.Empty;

    public EmailSettings Clone()
    {
        var copy = (EmailSettings)MemberwiseClone();
        copy.To = [..To ?? []];
        return copy;
    }

    /// <summary>What a file written by hand left out or as null, filled in; spaces around the values taken off.</summary>
    public void Normalize()
    {
        Host     = (Host ?? string.Empty).Trim();
        From     = (From ?? string.Empty).Trim();
        To       = (To ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim())
                             .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        UserName = (UserName ?? string.Empty).Trim();
        Password ??= string.Empty;
    }

    /// <summary>"dba@example.com and 2 more, by smtp.example.com:587", for a card, the log and the command line.</summary>
    public override string ToString() =>
        (To.Count == 0 ? "nobody" : To.Count == 1 ? To[0] : $"{To[0]} and {To.Count - 1} more") + $", by {Host}:{Port}";

    /// <summary>The recipients in a box or an option: between commas, semicolons or lines.</summary>
    public static List<string> ParseRecipients(string? text) =>
        (text ?? string.Empty).Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                              .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Whether it's one plain address, dba@example.com: no name, no list, nothing a header could be built from.</summary>
    public static bool IsAddress(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= 254 &&
        !text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or ',' or ';' or '"') &&
        MailAddress.TryCreate(text, out var address) && address.Address == text && address.Host.Length > 0;

    /// <summary>Checks the settings before they're saved, and again before a password is sent.</summary>
    public EmailSettingsCheck Check()
    {
        if (string.IsNullOrWhiteSpace(Host))
            return Fail("Enter the email (SMTP) server, e.g. smtp.example.com.", nameof(Host));
        if (Uri.CheckHostName(Host.Trim()) == UriHostNameType.Unknown)
            return Fail("The email server is a name or an address only, e.g. smtp.example.com, without https:// or a port.", nameof(Host));
        if (Port is < 1 or > 65535)
            return Fail("The port is a number from 1 to 65535: usually 587, or 465 for TLS from the start.", nameof(Port));
        if (!IsAddress(From))
            return Fail("Enter the address the email comes from, e.g. sqlvitals@example.com.", nameof(From));
        if (To.Count == 0)
            return Fail("Enter at least one address to send to.", nameof(To));
        if (To.FirstOrDefault(t => !IsAddress(t)) is { } wrong)
            return Fail($"\"{(wrong.Length > 60 ? wrong[..59] + "…" : wrong)}\" isn't an email address. Separate addresses with a comma.", nameof(To));
        if (To.Count > MaxRecipients)
            return Fail($"That's more than {MaxRecipients} recipients. Send to a distribution list instead.", nameof(To));
        if (UserName.Length == 0 && Password.Length > 0)
            return Fail("Enter the user name the password is for, or clear the password.", nameof(UserName));
        if (UserName.Length > 0 && Password.Length == 0)
            return Fail("Enter the password, or clear the user name for a server that asks for no sign-in.", nameof(Password));
        if (UserName.Length > 0 && Encryption == EmailEncryption.None)
            return Fail("A password isn't sent without encryption. Choose STARTTLS or TLS, or clear the user name and password.", nameof(Encryption));

        return new EmailSettingsCheck(null, null,
            Encryption == EmailEncryption.None                      ? "Emails are sent unencrypted: anyone on the way can read them." :
            Port == 465 && Encryption == EmailEncryption.StartTls   ? "Port 465 usually takes TLS from the start, not STARTTLS. Send a test message to check." :
            Port == 587 && Encryption == EmailEncryption.Tls        ? "Port 587 usually takes STARTTLS, not TLS from the start. Send a test message to check." :
            null);

        static EmailSettingsCheck Fail(string error, string field) => new(error, field, null);
    }
}
