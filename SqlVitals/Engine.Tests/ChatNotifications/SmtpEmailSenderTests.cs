using System.Net;
using System.Net.Sockets;
using MimeKit;
using SqlVitals.Engine.ChatNotifications;

namespace SqlVitals.Engine.Tests.ChatNotifications;

/// <summary>
/// Sending over SMTP (#297), against <see cref="FakeSmtpServer"/> on this PC: no test reaches a
/// real mail server.
/// </summary>
public sealed class SmtpEmailSenderTests
{
    private static readonly ChatMessage Message = new(ChatTone.Critical, "🔴 Critical: CPU on Sales-Prod", "",
        [new ChatFact("Figure", "97 % (threshold ≥ 90 %)"), new ChatFact("Started", "", new DateTime(2026, 12, 23, 5, 12, 0, DateTimeKind.Utc))],
        "Sent from SqlVitals on PC01") { About = "alert on Sales-Prod" };

    // Takes the fake's own certificate, which nothing else would.
    private static SmtpEmailSender Trusting() => new()
    {
        TestCertificate = (_, certificate, _, _) => certificate?.Subject == "CN=mail.example.test",
        Zone = TimeZoneInfo.Utc,
    };

    private static EmailSettings SignedIn(FakeSmtpServer server, string password = FakeSmtpServer.Password)
    {
        var settings = server.Settings();
        settings.UserName = "vitals";
        settings.Password = password;
        return settings;
    }

    [Theory]
    [InlineData(EmailEncryption.None)]
    [InlineData(EmailEncryption.StartTls)]
    [InlineData(EmailEncryption.Tls)]
    public async Task OneEmail_GoesToEveryRecipient_AsTextAndHtml(EmailEncryption encryption)
    {
        using var server = new FakeSmtpServer(encryption);

        var result = await Trusting().SendAsync(server.Settings("dba@example.test", "ops@example.test"), Message);

        Assert.True(result.IsSuccess, result.LogText());
        using var raw = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Assert.Single(server.Emails)));
        var email = await MimeMessage.LoadAsync(raw);
        Assert.Equal("Critical: CPU on Sales-Prod", email.Subject);
        Assert.Equal(["dba@example.test", "ops@example.test"], email.To.Mailboxes.Select(m => m.Address));
        Assert.Equal("sqlvitals@example.test", email.From.Mailboxes.Single().Address);
        Assert.Contains("Started: 2026-12-23 05:12 (UTC+00:00)", email.TextBody);
        Assert.Contains("97 % (threshold ≥ 90 %)", WebUtility.HtmlDecode(email.HtmlBody));
        Assert.Equal("auto-generated", email.Headers[HeaderId.AutoSubmitted]);
        Assert.Equal(encryption != EmailEncryption.None, server.Commands.Single(c => c.Line == "DATA").Encrypted);
    }

    [Theory]
    [InlineData(EmailEncryption.StartTls)]
    [InlineData(EmailEncryption.Tls)]
    public async Task ThePassword_IsSentOnlyOnceEncrypted(EmailEncryption encryption)
    {
        using var server = new FakeSmtpServer(encryption);

        var result = await Trusting().SendAsync(SignedIn(server), Message);

        Assert.True(result.IsSuccess, result.LogText());
        Assert.All(server.Commands.Where(c => c.Line.StartsWith("AUTH", StringComparison.Ordinal)), c => Assert.True(c.Encrypted));
        Assert.Contains(server.Commands, c => c.Line.StartsWith("AUTH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APasswordWithoutEncryption_IsRefused_BeforeConnecting()
    {
        using var server = new FakeSmtpServer();

        var result = await Trusting().SendAsync(SignedIn(server), Message);

        Assert.Equal(WebhookOutcome.Rejected, result.Outcome);
        Assert.Contains("isn't sent without encryption", result.Describe(ChatService.Email));
        Assert.Empty(server.Commands);
    }

    [Theory]
    [InlineData(EmailEncryption.StartTls)]
    [InlineData(EmailEncryption.Tls)]
    public async Task ACertificateThisPcDoesntTrust_IsRefused_AndNothingSent(EmailEncryption encryption)
    {
        using var server = new FakeSmtpServer(encryption);

        var result = await new SmtpEmailSender().SendAsync(SignedIn(server), Message);

        Assert.Equal(WebhookOutcome.NotSecure, result.Outcome);
        Assert.Contains("certificate", result.Describe(ChatService.Email));
        Assert.Null(RetryPolicy.Decide(result, 0, 0));
        Assert.Empty(server.Emails);
        Assert.DoesNotContain(server.Commands, c => c.Line.StartsWith("AUTH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServerWithoutStartTls_IsNotSentToInTheClear()
    {
        using var server = new FakeSmtpServer();
        var settings = server.Settings();
        settings.Encryption = EmailEncryption.StartTls;

        var result = await Trusting().SendAsync(settings, Message);

        Assert.Equal(WebhookOutcome.NotSecure, result.Outcome);
        Assert.Contains("doesn't offer STARTTLS", result.Describe(ChatService.Email));
        Assert.Empty(server.Emails);
    }

    [Fact]
    public async Task AWrongPassword_SaysTheSignInFailed_AndNeverThePassword()
    {
        using var server = new FakeSmtpServer(EmailEncryption.StartTls);

        var result = await Trusting().SendAsync(SignedIn(server, "Wr0ng-p4ss"), Message);

        Assert.Equal(WebhookOutcome.SignInFailed, result.Outcome);
        Assert.Contains("didn't accept the sign-in", result.Describe(ChatService.Email));
        // The fake repeats it in its answer, as a badly set up server might.
        Assert.DoesNotContain("Wr0ng", result.Describe(ChatService.Email) + result.LogText() + result.Problem(ChatService.Email) + result);
        Assert.Null(RetryPolicy.Decide(result, 0, 0));
    }

    [Fact]
    public async Task AServerThatTakesNoPassword_SaysSo()
    {
        using var server = new FakeSmtpServer(EmailEncryption.StartTls) { OffersSignIn = false };

        var result = await Trusting().SendAsync(SignedIn(server), Message);

        Assert.Equal(WebhookOutcome.SignInFailed, result.Outcome);
        Assert.Contains("takes no user name and password", result.Describe(ChatService.Email));
    }

    [Fact]
    public async Task AServerThatAsksForASignIn_SaysSo()
    {
        using var server = new FakeSmtpServer { Answers = { ["MAIL FROM"] = "530 5.7.0 Authentication required" } };

        var result = await Trusting().SendAsync(server.Settings(), Message);

        Assert.Equal(WebhookOutcome.SignInFailed, result.Outcome);
        Assert.Contains("asks for a user name and password", result.Describe(ChatService.Email));
    }

    [Fact]
    public async Task OneRefusedRecipient_DoesntKeepItFromTheOthers_AndIsNamed()
    {
        using var server = new FakeSmtpServer { Answers = { ["RCPT TO:<gone@"] = "550 5.1.1 no such user" } };

        var result = await Trusting().SendAsync(server.Settings("gone@example.test", "dba@example.test"), Message);

        Assert.True(result.IsSuccess, result.LogText());
        Assert.Single(server.Emails);
        Assert.Contains("refused gone@example.test", result.Describe(ChatService.Email));
        Assert.Contains("refused gone@example.test", result.LogText());
    }

    [Theory]
    [InlineData("454 4.7.0 Temporary authentication failure for vitals")]
    [InlineData("421 4.3.2 closing for vitals")]
    public async Task ASignInTheServerCantCheckNow_IsTriedAgain(string answer)
    {
        using var server = new FakeSmtpServer(EmailEncryption.StartTls) { Answers = { ["AUTH"] = answer } };

        var result = await Trusting().SendAsync(SignedIn(server), Message);

        Assert.Equal(WebhookOutcome.ServerError, result.Outcome);
        Assert.Contains("can't check the sign-in for now", result.Describe(ChatService.Email));
        Assert.DoesNotContain("vitals", result.ToString());
        Assert.NotNull(RetryPolicy.Decide(result, 0, 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecipientRefusedForNow_IsTheOnlyOneToTryAgain(bool permanentFirst)
    {
        using var server = new FakeSmtpServer { Answers =
        {
            ["RCPT TO:<gone@"] = "550 5.1.1 no such user",
            ["RCPT TO:<later@"] = "451 4.7.1 greylisted",
        } };
        string[] to = permanentFirst ? ["gone@example.test", "dba@example.test", "later@example.test"]
                                     : ["later@example.test", "dba@example.test", "gone@example.test"];

        var result = await Trusting().SendAsync(server.Settings(to), Message);

        Assert.Single(server.Emails);
        Assert.Equal((WebhookOutcome.ServerError, 451), (result.Outcome, result.StatusCode));
        Assert.Contains("it took the others, but it refused gone@example.test, and it refused later@example.test for now", result.Describe(ChatService.Email));
        Assert.Equal(["dba@example.test", "gone@example.test"], result.Settled.Order());
        Assert.NotNull(RetryPolicy.Decide(result, 0, 0));
    }

    [Fact]
    public async Task EveryRecipientRefused_OneForNow_IsTriedAgainForThatOne()
    {
        using var server = new FakeSmtpServer { Answers = { ["RCPT TO:<gone@"] = "550 no such user", ["RCPT TO:<later@"] = "451 greylisted" } };

        var result = await Trusting().SendAsync(server.Settings("gone@example.test", "later@example.test"), Message);

        Assert.Equal(WebhookOutcome.ServerError, result.Outcome);
        Assert.Equal(["gone@example.test"], result.Settled);
        Assert.Empty(server.Emails);
    }

    [Theory]
    [InlineData("550 5.1.1 no such user", WebhookOutcome.RecipientRejected, false)]
    [InlineData("451 4.7.1 greylisted, try again", WebhookOutcome.ServerError, true)]
    public async Task EveryRecipientRefused_SaysWhy_AndIsRetriedOnlyWhenTheServerSaysLater(string answer, WebhookOutcome outcome, bool retried)
    {
        using var server = new FakeSmtpServer { Answers = { ["RCPT"] = answer } };

        var result = await Trusting().SendAsync(server.Settings(), Message);

        Assert.Equal(outcome, result.Outcome);
        Assert.Contains("dba@example.test", result.Describe(ChatService.Email));
        Assert.Contains(answer[10..], result.Describe(ChatService.Email));
        Assert.Equal(retried, RetryPolicy.Decide(result, 0, 0) is not null);
        Assert.Empty(server.Emails);
    }

    [Fact]
    public async Task ARefusedFromAddress_SaysSo()
    {
        using var server = new FakeSmtpServer { Answers = { ["MAIL FROM"] = "553 5.1.8 not yours" } };

        var result = await Trusting().SendAsync(server.Settings(), Message);

        Assert.Equal(WebhookOutcome.Rejected, result.Outcome);
        Assert.Contains("refused the From address", result.Describe(ChatService.Email));
    }

    [Fact]
    public async Task NothingListening_IsRefused_AndRetried()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var settings = new EmailSettings { Host = "127.0.0.1", Port = port, From = "a@example.test", To = ["b@example.test"] };

        var result = await new SmtpEmailSender().SendAsync(settings, Message);

        Assert.Equal(WebhookOutcome.Unreachable, result.Outcome);
        Assert.Contains("connection was refused", result.Describe(ChatService.Email));
        Assert.NotNull(RetryPolicy.Decide(result, 0, 0));
    }

    [Fact]
    public async Task AServerNameThatIsntFound_SaysSo()
    {
        // .invalid never resolves (RFC 2606).
        var settings = new EmailSettings { Host = "mail.invalid", From = "a@example.test", To = ["b@example.test"] };

        var result = await new SmtpEmailSender().SendAsync(settings, Message);

        Assert.Equal(WebhookOutcome.Unreachable, result.Outcome);
        Assert.Contains("server name wasn't found", result.Describe(ChatService.Email));
    }

    [Fact]
    public async Task AServerThatSaysNothing_TimesOut_AndCancellingIsSaidAsThat()
    {
        using var server = new FakeSmtpServer { Silent = true };
        var sender = new SmtpEmailSender { Timeout = TimeSpan.FromMilliseconds(300) };

        Assert.Equal(WebhookOutcome.TimedOut, (await sender.SendAsync(server.Settings(), Message)).Outcome);

        using var cancel = new CancellationTokenSource(100);
        Assert.Equal(WebhookOutcome.Cancelled, (await new SmtpEmailSender().SendAsync(server.Settings(), Message, cancel.Token)).Outcome);
    }
}
