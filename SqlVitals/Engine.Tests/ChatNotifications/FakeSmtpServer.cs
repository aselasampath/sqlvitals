using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SqlVitals.Engine.ChatNotifications;

namespace SqlVitals.Engine.Tests.ChatNotifications;

/// <summary>
/// A mail server on this PC that keeps what it's given and sends nothing on (#297): plain, with
/// STARTTLS, or encrypted from the start, with a certificate of its own that nobody trusts.
/// </summary>
internal sealed class FakeSmtpServer : IDisposable
{
    public const string Password = "S3cret-p4ss";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly EmailEncryption _encryption;
    private readonly X509Certificate2? _certificate;

    public FakeSmtpServer(EmailEncryption encryption = EmailEncryption.None)
    {
        _encryption = encryption;
        if (encryption != EmailEncryption.None)
        {
            using var key  = RSA.Create(2048);
            using var made = new CertificateRequest("CN=mail.example.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
        }
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Its answer to a command that starts with this, in place of its own: "RCPT TO:&lt;gone@" → "550 …".</summary>
    public Dictionary<string, string> Answers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether it takes a user name and password once encrypted.</summary>
    public bool OffersSignIn { get; init; } = true;

    /// <summary>Never says a word.</summary>
    public bool Silent { get; init; }

    /// <summary>Each command, with whether the connection was encrypted then.</summary>
    public ConcurrentQueue<(string Line, bool Encrypted)> Commands { get; } = new();

    /// <summary>Each email's headers and body.</summary>
    public ConcurrentQueue<string> Emails { get; } = new();

    public EmailSettings Settings(params string[] to) => new()
    {
        Host = "127.0.0.1", Port = Port, Encryption = _encryption, From = "sqlvitals@example.test",
        To = to.Length > 0 ? [..to] : ["dba@example.test"],
    };

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            Stream stream = client.GetStream();
            var encrypted = false;
            async Task EncryptAsync()
            {
                var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                (stream, encrypted) = (tls, true);
            }
            Task Say(string text) => stream.WriteAsync(Encoding.UTF8.GetBytes(text + "\r\n"), _stop.Token).AsTask();
            async Task<string?> Hear()
            {
                var line = new List<byte>();
                var one  = new byte[1];
                while (await stream.ReadAsync(one, _stop.Token) == 1)
                {
                    if (one[0] == '\n')
                        return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
                    line.Add(one[0]);
                }
                return null;
            }

            if (Silent)
                await Task.Delay(Timeout.Infinite, _stop.Token);
            if (_encryption == EmailEncryption.Tls)
                await EncryptAsync();
            await Say("220 mail.example.test ESMTP");
            while (await Hear() is { } line)
            {
                Commands.Enqueue((line, encrypted));
                if (Answers.FirstOrDefault(a => line.StartsWith(a.Key, StringComparison.OrdinalIgnoreCase)) is { Value: { } answer })
                {
                    await Say(answer);
                    continue;
                }
                switch (line.Split(' ')[0].ToUpperInvariant())
                {
                    case "EHLO":
                        await Say("250-mail.example.test");
                        if (_encryption == EmailEncryption.StartTls && !encrypted)
                            await Say("250-STARTTLS");
                        if (OffersSignIn && encrypted)
                            await Say("250-AUTH PLAIN");
                        await Say("250 8BITMIME");
                        break;
                    case "STARTTLS":
                        await Say("220 go ahead");
                        await EncryptAsync();
                        break;
                    case "AUTH":
                        var said = Encoding.UTF8.GetString(Convert.FromBase64String(line.Split(' ')[^1]));
                        // Some servers do repeat it.
                        await Say(said.EndsWith("\0" + Password, StringComparison.Ordinal) ? "235 ok" : $"535 5.7.8 wrong: {said.Replace('\0', ' ')}");
                        break;
                    case "DATA":
                        await Say("354 go on");
                        var email = new StringBuilder();
                        while (await Hear() is { } part && part != ".")
                            email.Append(part).Append('\n');
                        Emails.Enqueue(email.ToString());
                        await Say("250 taken");
                        break;
                    case "QUIT":
                        await Say("221 bye");
                        return;
                    default:
                        await Say("250 ok");
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
                                      or System.Security.Authentication.AuthenticationException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _certificate?.Dispose();
    }
}
