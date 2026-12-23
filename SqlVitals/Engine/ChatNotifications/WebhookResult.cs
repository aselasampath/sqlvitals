using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace SqlVitals.Engine.ChatNotifications;

/// <summary>How a POST to a webhook, or an email (#297), went.</summary>
public enum WebhookOutcome
{
    /// <summary>Slack answered 200 "ok", or Teams 200: the message is in the channel.</summary>
    Posted,

    /// <summary>Teams answered 202: the workflow accepted it, which doesn't prove the card was posted.</summary>
    Accepted,

    /// <summary>404 or 410: the webhook doesn't exist or was removed.</summary>
    NotFound,

    /// <summary>Any other 4xx (not 429), or a redirect, which isn't followed.</summary>
    Rejected,

    /// <summary>429: too many messages.</summary>
    RateLimited,

    /// <summary>5xx.</summary>
    ServerError,

    /// <summary>A 2xx that isn't the service's own answer: a proxy block page or a Wi-Fi sign-in page.</summary>
    Unexpected,

    /// <summary>DNS, a refused connection, the proxy, TLS: the request never got an answer.</summary>
    Unreachable,

    /// <summary>No answer within <see cref="WebhookResult.Timeout"/>.</summary>
    TimedOut,

    /// <summary>Given up by SqlVitals itself, e.g. when it exits.</summary>
    Cancelled,

    /// <summary>Email (#297): the server's certificate isn't accepted, or the connection can't be encrypted as asked.</summary>
    NotSecure,

    /// <summary>Email: the server didn't take the user name and password.</summary>
    SignInFailed,

    /// <summary>Email: the server refused every recipient.</summary>
    RecipientRejected,
}

/// <summary>
/// The result of one POST to a webhook (#120). Built from the answer or the exception, never
/// from the URL, and never holding an exception's text, which could carry the URL.
/// </summary>
/// <param name="StatusCode">The HTTP status, when there was an answer.</param>
/// <param name="ServiceError">
/// What the service said, cleaned up and short, e.g. Slack's "invalid_token"; or, for
/// <see cref="WebhookOutcome.Unreachable"/>, why there was no answer. For a posted email, the
/// recipients the server refused while it took the others.
/// </param>
/// <param name="RetryAfter">From a 429's Retry-After header, when it had one.</param>
public sealed record WebhookResult(
    WebhookOutcome Outcome,
    int?           StatusCode,
    string?        ServiceError,
    TimeSpan       Elapsed,
    TimeSpan?      RetryAfter = null)
{
    /// <summary>How long a request may take before it's given up.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>How long an email may take (#297): a mail server says several things, some of them slowly on purpose.</summary>
    public static readonly TimeSpan EmailTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How much of an answer's body is read: enough for any error the services send.</summary>
    public const int MaxBodyBytes = 1024;

    private const int MaxServiceErrorLength = 200;

    /// <summary>
    /// For an email some recipients are to be tried again for: the others, whom the server took it
    /// for or refused for good. A retry leaves them out, so nobody gets it twice.
    /// </summary>
    public IReadOnlyList<string> Settled { get; init; } = [];

    public bool IsSuccess => Outcome is WebhookOutcome.Posted or WebhookOutcome.Accepted;

    /// <summary>Maps an HTTP answer to an outcome.</summary>
    /// <param name="mediaType">The answer's Content-Type media type, e.g. "text/html"; null when none.</param>
    public static WebhookResult FromResponse(ChatService service, int status, string? mediaType, string? body,
                                             TimeSpan elapsed, TimeSpan? retryAfter = null)
    {
        var isHtml = mediaType is not null && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase);
        // An HTML page is never what Slack or Teams says; it's a proxy's or a sign-in page's.
        var said = isHtml ? null : Clean(body);

        var outcome = status switch
        {
            >= 200 and < 300 when isHtml                                  => WebhookOutcome.Unexpected,
            200 when service == ChatService.Slack && said == "ok"          => WebhookOutcome.Posted,
            >= 200 and < 300 when service == ChatService.Slack             => WebhookOutcome.Unexpected,
            202                                                            => WebhookOutcome.Accepted,
            >= 200 and < 300                                               => WebhookOutcome.Posted,
            404 or 410                                                     => WebhookOutcome.NotFound,
            429                                                            => WebhookOutcome.RateLimited,
            407                                                            => WebhookOutcome.Unreachable,
            >= 500                                                         => WebhookOutcome.ServerError,
            _                                                              => WebhookOutcome.Rejected,
        };

        var error = outcome switch
        {
            WebhookOutcome.Posted or WebhookOutcome.Accepted => null,
            WebhookOutcome.Unreachable                       => "the proxy asked for a sign-in",
            WebhookOutcome.Unexpected                        => null,
            _ when status is >= 300 and < 400                => "it answered with a redirect, which SqlVitals doesn't follow",
            _                                                => said,
        };

        return new WebhookResult(outcome, status, error, elapsed, outcome == WebhookOutcome.RateLimited ? retryAfter : null);
    }

    /// <summary>
    /// Maps a ping's answer to an outcome (#170): any 2xx that isn't an HTML page (a proxy's or a
    /// sign-in page) is a success, since each monitoring service says "OK" its own way.
    /// </summary>
    public static WebhookResult FromPing(int status, string? mediaType, TimeSpan elapsed)
    {
        var result = FromResponse(ChatService.Teams, status, mediaType, body: null, elapsed);
        return result.Outcome == WebhookOutcome.Accepted ? result with { Outcome = WebhookOutcome.Posted } : result;
    }

    /// <summary>
    /// Maps a failed request to an outcome, from the exception's type only: its message may name
    /// the host or the URL, so it's never kept.
    /// </summary>
    /// <param name="timedOut">The request ran past <see cref="Timeout"/>.</param>
    /// <param name="cancelled">SqlVitals gave it up, e.g. on exit.</param>
    public static WebhookResult FromException(Exception ex, TimeSpan elapsed, bool timedOut = false, bool cancelled = false)
    {
        if (cancelled)
            return new WebhookResult(WebhookOutcome.Cancelled, null, null, elapsed);
        if (timedOut)
            return new WebhookResult(WebhookOutcome.TimedOut, null, null, elapsed);

        var why = ex is HttpRequestException http
            ? http.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError   => "its address couldn't be found (DNS)",
                HttpRequestError.ConnectionError       => "the connection failed (network or firewall)",
                HttpRequestError.SecureConnectionError => "the secure connection failed (a proxy or firewall may be inspecting HTTPS)",
                HttpRequestError.ProxyTunnelError      => "the proxy refused the connection (it may need a sign-in)",
                _                                      => "the request failed",
            }
            : ex switch
            {
                System.Security.Authentication.AuthenticationException => "the secure connection failed (a proxy or firewall may be inspecting HTTPS)",
                IOException                                             => "the connection was lost",
                _                                                       => "the request failed",
            };
        return new WebhookResult(WebhookOutcome.Unreachable, null, why, elapsed);
    }

    /// <summary>
    /// Retry-After as seconds ("30") or an HTTP date; null when missing or unreadable. Clamped to
    /// 1 second – 5 minutes, so a strange value can neither hammer the service nor stall a channel.
    /// </summary>
    public static TimeSpan? ParseRetryAfter(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        TimeSpan wait;
        if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            wait = TimeSpan.FromSeconds(seconds);
        else if (DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            wait = at - now;
        else
            return null;

        return wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1)
             : wait > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5)
             : wait;
    }

    /// <summary>
    /// The result in words, for the test message and the status: "Sent in 312 ms.", "The webhook
    /// doesn't exist or was removed (404).", "Rejected by Slack (403): invalid_token."
    /// </summary>
    public string Describe(ChatService service)
    {
        if (service == ChatService.Email)
            return DescribeEmail();
        var name = ChatServices.Name(service);
        var code = StatusCode is { } c ? $" ({c})" : string.Empty;
        return Outcome switch
        {
            WebhookOutcome.Posted      => $"Sent in {Ms(Elapsed)}.",
            WebhookOutcome.Accepted    => $"Accepted by the workflow in {Ms(Elapsed)}. Check the channel: Teams only confirms the workflow took the message, not that it was posted.",
            WebhookOutcome.NotFound    => $"The webhook doesn't exist or was removed{code}. Create a new one in {name} and paste its URL here.",
            WebhookOutcome.Rejected    => $"Rejected by {name}{code}" + (ServiceError is null ? "." : $": {ServiceError}."),
            WebhookOutcome.RateLimited => $"{name} says too many messages{code}. Try again in {(RetryAfter is { } r ? $"{Math.Ceiling(r.TotalSeconds):0} s" : "a minute")}.",
            WebhookOutcome.ServerError => $"{name} had a server error{code}. Try again in a minute.",
            WebhookOutcome.Unexpected  => $"Unexpected answer{code}: it didn't come from {name}. A proxy block page or a Wi-Fi sign-in page may be in the way.",
            WebhookOutcome.Unreachable => $"Can't reach {name}: {ServiceError ?? "the request failed"}{code}. Check the network, the proxy and the firewall.",
            WebhookOutcome.TimedOut    => $"Timed out: {name} didn't answer within {Timeout.TotalSeconds:0} seconds.",
            WebhookOutcome.Cancelled   => "Cancelled.",
            _                          => Outcome.ToString(),
        };
    }

    // Send test for an email channel (#297): what failed, and what to look at.
    private string DescribeEmail()
    {
        var code = StatusCode is { } c ? $" ({c})" : string.Empty;
        var said = ServiceError is null ? "." : $": {ServiceError.TrimEnd('.')}.";
        return Outcome switch
        {
            WebhookOutcome.Posted            => $"The email server took it in {Ms(Elapsed)}" +
                                                (ServiceError is null ? ". Check that it arrives, and isn't in the junk folder." : $", but {ServiceError}."),
            WebhookOutcome.Unreachable       => $"Can't reach the email server{said} Check the server name, the port and the firewall.",
            WebhookOutcome.NotSecure         => $"No secure connection to the email server{said} Nothing was sent.",
            WebhookOutcome.SignInFailed      => $"The email server didn't accept the sign-in{(ServiceError is null ? "" : $": {ServiceError}")}. " +
                                                "Check the user name and password. Some providers need an app password, or no longer take passwords.",
            WebhookOutcome.RecipientRejected => $"The email server refused the recipients{code}{said}",
            WebhookOutcome.ServerError       => $"The email server can't take it now{code}{said} Try again in a few minutes.",
            WebhookOutcome.Rejected          => $"The email server refused the message{code}{said}",
            WebhookOutcome.TimedOut          => $"Timed out: the email server didn't finish within {EmailTimeout.TotalSeconds:0} seconds. Check the port, the encryption and the firewall.",
            WebhookOutcome.Cancelled         => "Cancelled.",
            _                                => $"The email couldn't be sent{code}{said}",
        };
    }

    /// <summary>Short, for the app log: "posted (200) in 312 ms", "not found (404)", "timed out".</summary>
    public string LogText()
    {
        var code = StatusCode is { } c ? $" ({c})" : string.Empty;
        var text = Outcome switch
        {
            WebhookOutcome.Posted      => $"posted{code} in {Ms(Elapsed)}",
            WebhookOutcome.Accepted    => $"accepted{code} in {Ms(Elapsed)}",
            WebhookOutcome.NotFound    => $"webhook not found{code}",
            WebhookOutcome.Rejected    => $"rejected{code}",
            WebhookOutcome.RateLimited => $"rate limited{code}",
            WebhookOutcome.ServerError => $"server error{code}",
            WebhookOutcome.Unexpected  => $"unexpected answer{code}",
            WebhookOutcome.Unreachable => $"unreachable{code}",
            WebhookOutcome.TimedOut    => "timed out",
            WebhookOutcome.Cancelled   => "cancelled",
            WebhookOutcome.NotSecure   => "no secure connection",
            WebhookOutcome.SignInFailed      => $"sign-in refused{code}",
            WebhookOutcome.RecipientRejected => $"recipients refused{code}",
            _                          => Outcome.ToString(),
        };
        return ServiceError is null ? text : IsSuccess ? $"{text}, but {ServiceError}" : $"{text}: {ServiceError}";
    }

    /// <summary>
    /// What's wrong, in a few words, for the Windows notification when a channel starts failing
    /// (#122): "webhook not found", "can't reach Slack". Without the service's own error text,
    /// which the status in Settings shows.
    /// </summary>
    public string Problem(ChatService service)
    {
        var name = service == ChatService.Email ? "the email server" : ChatServices.Name(service);
        return Outcome switch
        {
            WebhookOutcome.NotSecure   => $"no secure connection to {name}",
            WebhookOutcome.SignInFailed      => $"{name} didn't accept the sign-in",
            WebhookOutcome.RecipientRejected => $"{name} refused the recipients",
            WebhookOutcome.NotFound    => "webhook not found",
            WebhookOutcome.Rejected    => $"rejected by {name}",
            WebhookOutcome.RateLimited => $"{name} says too many messages",
            WebhookOutcome.ServerError => $"{name} has a server error",
            WebhookOutcome.Unexpected  => "an unexpected answer, from a proxy or a sign-in page",
            WebhookOutcome.Unreachable => $"can't reach {name}",
            WebhookOutcome.TimedOut    => $"{name} didn't answer in time",
            _                          => "the message couldn't be sent",
        };
    }

    private static string Ms(TimeSpan span) => $"{Math.Max(0, span.TotalMilliseconds):0} ms";

    private static readonly Regex Link = new(@"(?i)\b(?:https?|ftp)://\S+", RegexOptions.Compiled);

    // What the service said, safe to show and log: printable, one line, short, and without any
    // link (an error could echo the URL it was sent to).
    internal static string? Clean(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        var text = new StringBuilder(Math.Min(body.Length, MaxServiceErrorLength + 1));
        var space = false;
        foreach (var ch in body)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                space = text.Length > 0;
                continue;
            }
            if (space)
                text.Append(' ');
            space = false;
            text.Append(ch);
            if (text.Length > MaxServiceErrorLength * 2)
                break;
        }

        var cleaned = Link.Replace(text.ToString(), "[link removed]");
        if (cleaned.Length > MaxServiceErrorLength)
            cleaned = cleaned[..(MaxServiceErrorLength - 1)] + "…";
        return cleaned.Length == 0 ? null : cleaned;
    }
}

/// <summary>
/// Posts JSON to a webhook (#120). The only way SqlVitals reaches Slack or Teams, so tests use a
/// fake and no test ever calls a real webhook. Email has its own, <see cref="IEmailSender"/>.
/// </summary>
public interface IWebhookSender
{
    /// <summary>
    /// Posts <paramref name="json"/>, giving up after <see cref="WebhookResult.Timeout"/>. Never
    /// throws for an HTTP or network failure: it returns a <see cref="WebhookResult"/> instead.
    /// </summary>
    Task<WebhookResult> SendAsync(Uri url, string json, ChatService service, CancellationToken cancel = default);

    /// <summary>
    /// Calls a heartbeat's ping URL (#170) with a GET, as dead man's switch services expect, and
    /// says how it went (<see cref="WebhookResult.FromPing"/>). Never throws for a failure.
    /// </summary>
    Task<WebhookResult> PingAsync(Uri url, CancellationToken cancel = default);
}
