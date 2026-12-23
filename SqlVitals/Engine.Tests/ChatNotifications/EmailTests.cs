using SqlVitals.Engine.Alerts;
using SqlVitals.Engine.ChatNotifications;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Engine.Tests.ChatNotifications;

/// <summary>An email channel's settings, and what its emails say (#297).</summary>
public sealed class EmailTests
{
    private static readonly DateTime Started = new(2026, 12, 23, 5, 12, 0, DateTimeKind.Utc);

    private static EmailSettings Good() => new()
    {
        Host = "smtp.example.com", From = "sqlvitals@example.com", To = ["dba@example.com"], UserName = "vitals", Password = "S3cret",
    };

    private static EmailSettings With(Action<EmailSettings> change)
    {
        var settings = Good();
        change(settings);
        return settings;
    }

    private static RaisedAlert Alert(HealthIndicator indicator, HealthLevel severity) =>
        new(new Alert(Guid.NewGuid(), Guid.NewGuid(), indicator, severity, Started, null, 97, 90, ""));

    // ── Settings ──────────────────────────────────────────────────────────

    [Fact]
    public void ANewChannel_IsEncrypted_OnTheUsualPort()
    {
        Assert.Equal((EmailEncryption.StartTls, 587), (new EmailSettings().Encryption, new EmailSettings().Port));
        Assert.Equal(new EmailSettingsCheck(null, null, null), Good().Check());
    }

    [Fact]
    public void WhatCantBeSaved_NamesTheField()
    {
        Assert.Equal("Host", With(s => s.Host = "").Check().Field);
        Assert.Equal("Host", With(s => s.Host = "https://smtp.example.com").Check().Field);
        Assert.Equal("Host", With(s => s.Host = "smtp.example.com:587").Check().Field);
        Assert.Equal("Port", With(s => s.Port = 0).Check().Field);
        Assert.Equal("From", With(s => s.From = "sqlvitals").Check().Field);
        Assert.Equal("To", With(s => s.To = []).Check().Field);
        Assert.Equal("To", With(s => s.To = ["dba@example.com", "nobody"]).Check().Field);
        Assert.Equal("To", With(s => s.To = [..Enumerable.Range(0, 51).Select(i => $"a{i}@example.com")]).Check().Field);
        Assert.Equal("Password", With(s => s.Password = "").Check().Field);
        Assert.Equal("UserName", With(s => s.UserName = "").Check().Field);

        var clear = With(s => s.Encryption = EmailEncryption.None).Check();
        Assert.Equal("Encryption", clear.Field);
        Assert.Contains("isn't sent without encryption", clear.Error);
    }

    [Fact]
    public void ARelayWithoutSignIn_MayBeUnencrypted_WithAWarning()
    {
        var check = With(s => (s.UserName, s.Password, s.Encryption) = ("", "", EmailEncryption.None)).Check();

        Assert.True(check.IsValid);
        Assert.Contains("unencrypted", check.Warning);
    }

    [Theory]
    [InlineData("dba@example.com", true)]
    [InlineData("first.last+sql@mail.example.co.uk", true)]
    [InlineData("DBA <dba@example.com>", false)]
    [InlineData("dba@example.com\r\nBcc: other@example.com", false)]
    [InlineData("dba@example.com,other@example.com", false)]
    [InlineData("dba@", false)]
    [InlineData("", false)]
    public void AnAddress_IsOnePlainOne(string text, bool address) => Assert.Equal(address, EmailSettings.IsAddress(text));

    [Fact]
    public void Recipients_AreSplit_AtCommasSemicolonsAndLines() =>
        Assert.Equal(["a@x.com", "b@x.com", "c@x.com"], EmailSettings.ParseRecipients(" a@x.com, b@x.com;\r\nc@x.com ; A@x.com"));

    [Fact]
    public void ThePassword_IsInNoText()
    {
        var channel = new ChatChannel { Name = "On call", Service = ChatService.Email, Email = Good() };

        Assert.Equal("On call (Email, dba@example.com, by smtp.example.com:587)", channel.ToString());
        Assert.DoesNotContain("S3cret", new ChannelTarget("On call", Good()) + Good().ToString() + channel);
        Assert.NotSame(channel.Email, channel.Clone().Email);
    }

    // ── What it says ──────────────────────────────────────────────────────

    [Fact]
    public void TheSubject_SaysTheSeverityCheckAndServerFirst()
    {
        static string Subject(params RaisedAlert[] alerts) => EmailFormatter.Subject(ChatMessageBuilder.Raised("Sales-Prod", alerts, "PC01"));

        Assert.Equal("Critical: CPU on Sales-Prod", Subject(Alert(HealthIndicator.Cpu, HealthLevel.Critical)));
        Assert.Equal("Now critical: CPU on Sales-Prod", Subject(Alert(HealthIndicator.Cpu, HealthLevel.Critical) with { NowCritical = true }));
        // The critical one is named, whatever the order they came in.
        Assert.Equal("Critical: Blocking and 1 more on Sales-Prod",
                     Subject(Alert(HealthIndicator.Cpu, HealthLevel.Warning), Alert(HealthIndicator.Blocking, HealthLevel.Critical)));
        Assert.Equal("SqlVitals test message", EmailFormatter.Subject(ChatMessageBuilder.Test("PC01", null, ChatService.Email)));
        Assert.StartsWith("SqlVitals heartbeat", EmailFormatter.Subject(ChatMessageBuilder.Heartbeat(["A"], "PC01", Started, HeartbeatSchedule.EveryHours(6))));
    }

    [Fact]
    public void SeveralAlertsOfOneSample_AreOneEmail_ALineEach()
    {
        var message = ChatMessageBuilder.Raised("Sales-Prod",
            [Alert(HealthIndicator.Cpu, HealthLevel.Warning), Alert(HealthIndicator.Blocking, HealthLevel.Critical)], "PC01");

        var email = EmailFormatter.Format(message, TimeZoneInfo.FindSystemTimeZoneById("Asia/Colombo"));

        Assert.Contains("- Blocking: critical, ", email.Text);
        Assert.Contains("- CPU: warning, ", email.Text);
        Assert.Contains("since 2026-12-23 10:42 (UTC+05:30)", email.Text);
        Assert.Contains("threshold", email.Text);
        Assert.Contains("Sent from SqlVitals on PC01", email.Text);
    }

    [Fact]
    public void AServersName_CantAddAHeader_OrMarkup()
    {
        var message = ChatMessageBuilder.Raised("Sales\r\nBcc: thief@example.com <script>alert(1)</script>", [Alert(HealthIndicator.Cpu, HealthLevel.Critical)], "PC01");

        var email = EmailFormatter.Format(message, TimeZoneInfo.Utc);
        var mime  = new SmtpEmailSender { Zone = TimeZoneInfo.Utc }.Mime(Good(), message);

        Assert.DoesNotContain(email.Subject, char.IsControl);
        Assert.DoesNotContain("<script", email.Html);
        Assert.Contains("&lt;script&gt;", email.Html);
        Assert.Empty(mime.Bcc);
        using var written = new MemoryStream();
        mime.WriteTo(written);
        Assert.DoesNotContain("\nBcc:", System.Text.Encoding.UTF8.GetString(written.ToArray()));
    }

    [Fact]
    public void ALongSubject_IsCut_WithoutHalfACharacter()
    {
        var subject = EmailFormatter.Subject(new ChatMessage(ChatTone.Neutral, "Critical: " + string.Concat(Enumerable.Repeat("😀", 200)), "", [], null));

        Assert.True(subject.Length <= 150);
        Assert.False(char.IsHighSurrogate(subject[^2]));
        Assert.EndsWith("…", subject);
    }

    [Fact]
    public void TheHeartbeatSteps_AreForEmail() =>
        Assert.Contains("email the same people", HeartbeatSetup.Steps(ChatService.Email, HeartbeatSchedule.EveryHours(6), "PC01"));
}
