using System.Globalization;
using System.Net;
using System.Text;

namespace SqlVitals.Engine.ChatNotifications;

/// <summary>An email as it's sent, before the headers are written: one line of subject, and the body both ways.</summary>
public sealed record EmailContent(string Subject, string Text, string Html);

/// <summary>
/// Writes a <see cref="ChatMessage"/> as an email (#297): the same facts as a Slack or Teams
/// message, so no query text, login or connection string either (#175). Nobody's mail program
/// knows the reader's time zone for a time in the text, so times are this PC's, with the offset.
/// </summary>
public static class EmailFormatter
{
    // A phone shows about 40 characters; more is still useful on a wide screen.
    private const int MaxSubject = 150;

    public static EmailContent Format(ChatMessage message, TimeZoneInfo zone) =>
        new(Subject(message), Text(message, zone), Html(message, zone));

    /// <summary>
    /// The severity, check and server first: "Critical: CPU on Sales-Prod", "Critical: CPU and 2
    /// more on Sales-Prod". No emoji: some mail programs and filters show them as question marks.
    /// </summary>
    public static string Subject(ChatMessage message)
    {
        var subject = message is { Lines.Count: > 0, Digest: { Kind: ChatMessageKind.Raised or ChatMessageKind.Recovered, Indicators.Count: > 1 } digest }
            ? (digest.Kind == ChatMessageKind.Recovered ? "Back to normal" : digest.Critical ? "Critical" : "Warning") +
              $": {digest.Indicators[0]} and {digest.Indicators.Count - 1} more on {digest.Connection}"
            : message.Title;
        subject = OneLine(subject);

        // The title's emoji.
        var start = 0;
        while (start < subject.Length && subject[start] > 127 && !char.IsLetterOrDigit(subject, start))
            start += char.IsSurrogatePair(subject, start) ? 2 : 1;
        if (start > 0)
            subject = subject[start..].TrimStart();
        return Fit(subject);
    }

    private static string Text(ChatMessage message, TimeZoneInfo zone)
    {
        var text = new StringBuilder(OneLine(message.Title)).Append("\r\n");
        if (message.Text.Length > 0)
            text.Append("\r\n").Append(OneLine(message.Text)).Append("\r\n");
        if (message.Facts.Count > 0)
        {
            text.Append("\r\n");
            foreach (var fact in message.Facts)
                text.Append(CultureInfo.InvariantCulture, $"{OneLine(fact.Title)}: {Value(fact, zone)}\r\n");
        }
        if (message.Lines.Count > 0)
        {
            text.Append("\r\n");
            foreach (var line in message.Lines)
                text.Append(CultureInfo.InvariantCulture, $"- {OneLine(line.Label)}: {LineText(line, zone)}\r\n");
            if (message.More > 0)
                text.Append(CultureInfo.InvariantCulture, $"...and {message.More} more\r\n");
        }
        if (message.SentFrom is { } from)
            text.Append("\r\n").Append(OneLine(from)).Append("\r\n");
        return text.ToString();
    }

    // Styles on the elements themselves, no image, link or script: mail programs drop the rest,
    // and nothing is fetched when it's opened. Every value goes through E.
    private static string Html(ChatMessage message, TimeZoneInfo zone)
    {
        var colour = message.Tone switch
        {
            ChatTone.Critical => "#c42b1c",
            ChatTone.Warning  => "#b35900",
            ChatTone.Good     => "#107c10",
            _                 => "#444444",
        };
        var html = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head>");
        html.Append("<body style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#222222\">");
        html.Append(CultureInfo.InvariantCulture, $"<p style=\"font-size:17px;font-weight:bold;color:{colour};margin:0 0 12px\">{E(message.Title)}</p>");
        if (message.Text.Length > 0)
            html.Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 12px\">{E(message.Text)}</p>");
        if (message.Facts.Count > 0)
        {
            html.Append("<table cellpadding=\"0\" cellspacing=\"0\" style=\"font-size:14px;margin:0 0 12px\">");
            foreach (var fact in message.Facts)
                html.Append(CultureInfo.InvariantCulture,
                    $"<tr><td style=\"padding:2px 16px 2px 0;color:#666666;vertical-align:top\">{E(fact.Title)}</td><td style=\"padding:2px 0\">{E(Value(fact, zone))}</td></tr>");
            html.Append("</table>");
        }
        if (message.Lines.Count > 0)
        {
            html.Append("<ul style=\"margin:0 0 12px;padding-left:20px\">");
            foreach (var line in message.Lines)
                html.Append(CultureInfo.InvariantCulture, $"<li style=\"margin:2px 0\"><b>{E(line.Label)}</b> {E(LineText(line, zone))}</li>");
            if (message.More > 0)
                html.Append(CultureInfo.InvariantCulture, $"<li>…and {message.More} more</li>");
            html.Append("</ul>");
        }
        if (message.SentFrom is { } from)
            html.Append(CultureInfo.InvariantCulture, $"<p style=\"font-size:12px;color:#666666;margin:0\">{E(from)}</p>");
        return html.Append("</body></html>").ToString();

        static string E(string text) => WebUtility.HtmlEncode(OneLine(text));
    }

    private static string Value(ChatFact fact, TimeZoneInfo zone) => fact.TimeUtc is { } time ? Time(time, zone) : OneLine(fact.Value);

    // The severity in words: in Slack it's the emoji's.
    private static string LineText(ChatLine line, TimeZoneInfo zone) =>
        (line.Tone switch { ChatTone.Critical => "critical, ", ChatTone.Warning => "warning, ", _ => "" }) +
        OneLine(line.Text) + (line.SinceUtc is { } since ? $", since {Time(since, zone)}" : "");

    /// <summary>"2026-12-23 10:42 (UTC+05:30)".</summary>
    internal static string Time(DateTime utc, TimeZoneInfo zone)
    {
        var at = TimeZoneInfo.ConvertTime(new DateTimeOffset(ChatFormatter.Utc(utc)), zone);
        var sign = at.Offset < TimeSpan.Zero ? "-" : "+";
        return string.Create(CultureInfo.InvariantCulture, $"{at:yyyy-MM-dd HH:mm} (UTC{sign}{at.Offset:hh\\:mm})");
    }

    // A server or database name may hold anything: a line break in a subject would start a new header.
    private static string OneLine(string text) =>
        text.Any(char.IsControl) ? new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim() : text;

    private static string Fit(string text)
    {
        if (text.Length <= MaxSubject)
            return text;
        var end = char.IsHighSurrogate(text[MaxSubject - 2]) ? MaxSubject - 2 : MaxSubject - 1;
        return text[..end] + "…";
    }
}
