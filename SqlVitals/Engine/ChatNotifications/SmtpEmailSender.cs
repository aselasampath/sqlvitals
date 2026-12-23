using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace SqlVitals.Engine.ChatNotifications;

/// <summary>Sends email (#297). The only way SqlVitals reaches a mail server, so tests can use a fake.</summary>
public interface IEmailSender
{
    /// <summary>
    /// Sends one email to all the recipients, giving up after <see cref="WebhookResult.EmailTimeout"/>.
    /// Never throws for a failure: it returns a <see cref="WebhookResult"/>, without the password.
    /// </summary>
    Task<WebhookResult> SendAsync(EmailSettings email, ChatMessage message, CancellationToken cancel = default);
}

/// <summary>
/// Sends over SMTP with MailKit, which Microsoft recommends over System.Net.Mail's own client. A
/// connection per email: alerts are rare, and mail servers drop one left idle.
///
/// The server's certificate is always checked, and a password is never sent without encryption,
/// whatever the settings file says. A failure is told by its kind; the server's own words are kept
/// only where they can't repeat the password, so never from signing in.
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    /// <summary>How long one email may take; shorter in tests.</summary>
    internal TimeSpan Timeout { get; init; } = WebhookResult.EmailTimeout;

    /// <summary>The certificate errors to accept: none, but a test's own certificate.</summary>
    internal RemoteCertificateValidationCallback? TestCertificate { get; init; }

    internal TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;

    // One address the server refuses mustn't keep the alert from the others.
    private sealed class Request(MimeMessage message) : SmtpSendRequest(message)
    {
        public List<string> Refused { get; } = [];
        public SmtpResponse? Why { get; private set; }

        public override void OnRecipientNotAccepted(MailboxAddress recipient, SmtpResponse response)
        {
            Refused.Add(recipient.Address);
            Why ??= response;
        }
    }

    public async Task<WebhookResult> SendAsync(EmailSettings email, ChatMessage message, CancellationToken cancel = default)
    {
        var started = Stopwatch.GetTimestamp();
        TimeSpan Elapsed() => Stopwatch.GetElapsedTime(started);

        if (email.Check() is { Error: { } wrong })
            return new WebhookResult(WebhookOutcome.Rejected, null, $"the saved email settings can't be used ({wrong.TrimEnd('.')})", Elapsed());

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(Timeout);
        SslPolicyErrors? certificate = null;
        var signingIn = false;
        var request = new Request(Mime(email, message));
        using var client = new SmtpClient();
        try
        {
            // As for the webhooks: revocation isn't looked up, since a list that can't be reached
            // from inside a network would stop every alert.
            client.CheckCertificateRevocation = false;
            client.ServerCertificateValidationCallback = (sender, cert, chain, errors) =>
            {
                if (errors == SslPolicyErrors.None || TestCertificate?.Invoke(sender, cert, chain, errors) == true)
                    return true;
                certificate = errors;
                return false;
            };

            await client.ConnectAsync(email.Host, email.Port, email.Encryption switch
            {
                EmailEncryption.Tls  => SecureSocketOptions.SslOnConnect,
                EmailEncryption.None => SecureSocketOptions.None,
                _                    => SecureSocketOptions.StartTls,   // fails when the server doesn't offer it
            }, timeout.Token).ConfigureAwait(false);

            if (email.UserName.Length > 0)
            {
                if (!client.IsSecure)
                    return new WebhookResult(WebhookOutcome.NotSecure, null, "the connection isn't encrypted, so the password wasn't sent", Elapsed());
                signingIn = true;
                await client.AuthenticateAsync(email.UserName, email.Password, timeout.Token).ConfigureAwait(false);
                signingIn = false;
            }

            await client.SendAsync(FormatOptions.Default, request, timeout.Token).ConfigureAwait(false);
            var sent = new WebhookResult(WebhookOutcome.Posted, null,
                                         request.Refused.Count == 0 ? null : $"the server refused {string.Join(", ", request.Refused)}", Elapsed());
            try { await client.DisconnectAsync(quit: true, timeout.Token).ConfigureAwait(false); }
            catch { /* it has the email */ }
            return sent;
        }
        catch (OperationCanceledException)
        {
            return new WebhookResult(cancel.IsCancellationRequested ? WebhookOutcome.Cancelled : WebhookOutcome.TimedOut, null, null, Elapsed());
        }
        catch (SmtpCommandException) when (request.Refused.Count >= email.To.Count && request.Why is not null)
        {
            return RecipientsRefused(request, request.Why, Elapsed());
        }
        catch (Exception ex)
        {
            return FromException(ex, certificate, signingIn, Elapsed());
        }
    }

    private static WebhookResult RecipientsRefused(Request request, SmtpResponse why, TimeSpan elapsed) =>
        // 4xx is "not now" (greylisting asks for a second try), 5xx is "no".
        new((int)why.StatusCode < 500 ? WebhookOutcome.ServerError : WebhookOutcome.RecipientRejected, (int)why.StatusCode,
            Join($"it refused {string.Join(", ", request.Refused)}", why.ResponseText), elapsed);

    /// <summary>What went wrong, from the exception's type; its text only where it's the server's answer to the email itself.</summary>
    internal static WebhookResult FromException(Exception ex, SslPolicyErrors? certificate, bool signingIn, TimeSpan elapsed)
    {
        WebhookResult Result(WebhookOutcome outcome, string? why, int? status = null) => new(outcome, status, why, elapsed);

        switch (ex)
        {
            case SslHandshakeException when certificate is { } errors:
                return Result(WebhookOutcome.NotSecure,
                    errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? "its certificate is for another server name" :
                    errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable) ? "it has no certificate" :
                    "its certificate isn't trusted on this PC (self-signed, expired, or from an authority this PC doesn't know)");
            case SslHandshakeException:
                return Result(WebhookOutcome.NotSecure, "the encrypted connection couldn't be set up. The port and the encryption may not match");
            case NotSupportedException when signingIn:
                return Result(WebhookOutcome.SignInFailed, "it takes no user name and password on this port");
            case NotSupportedException:
                return Result(WebhookOutcome.NotSecure, "it doesn't offer STARTTLS on this port");
            // Never with the server's words: some repeat what was sent.
            case AuthenticationException:
            case SmtpCommandException when signingIn:
                return Result(WebhookOutcome.SignInFailed, null);
            case ServiceNotAuthenticatedException:
                return Result(WebhookOutcome.SignInFailed, "it asks for a user name and password");
            case SmtpCommandException command:
                var status = (int)command.StatusCode;
                var what   = command.ErrorCode == SmtpErrorCode.SenderNotAccepted ? "it refused the From address" : null;
                return Result(status is >= 400 and < 500 ? WebhookOutcome.ServerError : WebhookOutcome.Rejected,
                              Join(what, command.Message), status);
            case SocketException socket:
                return Result(WebhookOutcome.Unreachable, socket.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "the server name wasn't found (DNS)",
                    SocketError.ConnectionRefused                                          => "the connection was refused (nothing listens on that port, or a firewall)",
                    _                                                                      => "the connection failed (network or firewall)",
                });
            case SmtpProtocolException or IOException or ServiceNotConnectedException:
                return Result(WebhookOutcome.Unreachable, "the connection was lost. The port and the encryption may not match");
            default:
                return Result(WebhookOutcome.Unreachable, $"the email couldn't be sent ({ex.GetType().Name})");
        }
    }

    private static string? Join(string? what, string? said) =>
        (what, WebhookResult.Clean(said)) switch
        {
            (null, var text)     => text,
            (var text, null)     => text,
            var (first, second)  => $"{first}: {second}",
        };

    internal MimeMessage Mime(EmailSettings email, ChatMessage message)
    {
        var content = EmailFormatter.Format(message, Zone);
        var mime = new MimeMessage { Subject = content.Subject };
        mime.From.Add(new MailboxAddress("SqlVitals", email.From));
        foreach (var to in email.To)
            mime.To.Add(new MailboxAddress(null, to));
        // No out-of-office answers to an alert.
        mime.Headers.Add(HeaderId.AutoSubmitted, "auto-generated");
        mime.Headers.Add("X-Auto-Response-Suppress", "All");
        if (message.Tone == ChatTone.Critical)
            mime.Importance = MessageImportance.High;
        mime.Body = new BodyBuilder { TextBody = content.Text, HtmlBody = content.Html }.ToMessageBody();
        return mime;
    }
}
