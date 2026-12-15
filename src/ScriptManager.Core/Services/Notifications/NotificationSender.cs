using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services.Notifications;

/// <summary>Delivers a <see cref="NotificationMessage"/> to one channel. Throws on failure.</summary>
public sealed partial class NotificationSender
{
    public const string DefaultWebhookTemplate = "{\"title\": \"{title}\", \"content\": \"{content}\"}";
    public const string DefaultBarkServer = "https://api.day.app";

    /// <summary>WeCom robot markdown is limited to 4096 bytes.</summary>
    private const int WeComMaxBytes = 4000;
    private const int DiscordEmbedMax = 4000;
    private const int OneBotMaxChars = 3000;
    private const int DiscordMaxFiles = 10;
    private const long DiscordMaxUploadBytes = 9 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly Func<string, string, Task>? _systemNotify;

    /// <param name="systemNotify">Shows a Windows notification (title, body); null when not available.</param>
    public NotificationSender(HttpClient? http = null, Func<string, string, Task>? systemNotify = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _systemNotify = systemNotify;
    }

    public Task SendAsync(NotificationChannelConfig channel, NotificationMessage message, bool includeReports, CancellationToken ct = default)
        => channel.Type switch
        {
            NotificationChannelType.System => SendSystemAsync(message),
            NotificationChannelType.Smtp => SendMailAsync(channel, message, includeReports, ct),
            NotificationChannelType.ServerChan => SendServerChanAsync(channel, message, ct),
            NotificationChannelType.PushPlus => SendPushPlusAsync(channel, message, ct),
            NotificationChannelType.WeCom => SendWeComAsync(channel, message, ct),
            NotificationChannelType.DingTalk => SendDingTalkAsync(channel, message, ct),
            NotificationChannelType.Feishu => SendFeishuAsync(channel, message, ct),
            NotificationChannelType.Bark => SendBarkAsync(channel, message, ct),
            NotificationChannelType.Discord => SendDiscordAsync(channel, message, includeReports, ct),
            NotificationChannelType.OneBot => SendOneBotAsync(channel, message, ct),
            NotificationChannelType.CustomWebhook => SendWebhookAsync(channel, message, ct),
            _ => throw new NotSupportedException(channel.Type.ToString())
        };

    // ------------------------------------------------------------------ System

    private Task SendSystemAsync(NotificationMessage message)
    {
        if (_systemNotify is null) throw new InvalidOperationException("Windows notifications are not available.");
        return _systemNotify(message.Title, message.Short);
    }

    // ------------------------------------------------------------------ SMTP

    private static async Task SendMailAsync(NotificationChannelConfig c, NotificationMessage message, bool includeReports, CancellationToken ct)
    {
        Require(c.SmtpHost, "SMTP server");
        Require(c.SmtpUser, "sender address");
        Require(c.SmtpPassword, "password / authorization code");

        var recipients = SplitAddresses(string.IsNullOrWhiteSpace(c.SmtpTo) ? c.SmtpUser : c.SmtpTo);
        if (recipients.Count == 0) throw new ArgumentException("No recipient address.");

        var mail = new MimeMessage();
        mail.From.Add(new MailboxAddress("OK-Manager", c.SmtpUser.Trim()));
        foreach (var to in recipients) mail.To.Add(MailboxAddress.Parse(to));
        mail.Subject = message.Title;

        var body = new BodyBuilder { TextBody = message.Text, HtmlBody = message.Html };
        if (includeReports)
        {
            foreach (var a in message.Attachments)
                body.Attachments.Add(a.FileName, a.Content, ContentType.Parse(a.MediaType + "; charset=utf-8"));
        }
        mail.Body = body.ToMessageBody();

        using var smtp = new SmtpClient { Timeout = 30_000 };
        var port = c.SmtpPort > 0 ? c.SmtpPort : 465;
        var security = port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable;
        await smtp.ConnectAsync(c.SmtpHost.Trim(), port, security, ct).ConfigureAwait(false);
        await smtp.AuthenticateAsync(c.SmtpUser.Trim(), c.SmtpPassword, ct).ConfigureAwait(false);
        await smtp.SendAsync(FormatOptions.Default, new SmtpSendRequest(mail), ct).ConfigureAwait(false);
        await smtp.DisconnectAsync(true, ct).ConfigureAwait(false);
    }

    public static IReadOnlyList<string> SplitAddresses(string value) =>
        value.Split(new[] { ',', ';', '，', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // ------------------------------------------------------------------ Server酱

    public static string ServerChanUrl(string sendKey)
    {
        var key = sendKey.Trim();
        if (key.StartsWith("sctp", StringComparison.Ordinal))
        {
            var m = ServerChan3Regex().Match(key);
            if (!m.Success) throw new ArgumentException("Invalid Server酱³ SendKey (sctp<uid>t...).");
            return $"https://{m.Groups[1].Value}.push.ft07.com/send/{key}.send";
        }
        return $"https://sctapi.ftqq.com/{key}.send";
    }

    [GeneratedRegex(@"^sctp(\d+)t")]
    private static partial Regex ServerChan3Regex();

    private async Task SendServerChanAsync(NotificationChannelConfig c, NotificationMessage message, CancellationToken ct)
    {
        Require(c.Token, "SendKey");
        var body = new JsonObject { ["title"] = Clip(message.Title, 32), ["desp"] = message.Markdown };
        var json = await PostJsonAsync(ServerChanUrl(c.Token), body, ct).ConfigureAwait(false);
        EnsureCode(json, "code", 0);
    }

    // ------------------------------------------------------------------ PushPlus

    private async Task SendPushPlusAsync(NotificationChannelConfig c, NotificationMessage message, CancellationToken ct)
    {
        Require(c.Token, "token");
        var body = new JsonObject
        {
            ["token"] = c.Token.Trim(),
            ["title"] = message.Title,
            ["content"] = message.Html,
            ["template"] = "html"
        };
        if (!string.IsNullOrWhiteSpace(c.Topic)) body["topic"] = c.Topic.Trim();
        var json = await PostJsonAsync("https://www.pushplus.plus/send", body, ct).ConfigureAwait(false);
        EnsureCode(json, "code", 200);
    }

    // ------------------------------------------------------------------ WeCom

    private async Task SendWeComAsync(NotificationChannelConfig c, NotificationMessage message, CancellationToken ct)
    {
        Require(c.Url, "webhook URL");
        var content = ClipUtf8($"### {message.Title}\n{message.Markdown}", WeComMaxBytes);
        var body = new JsonObject
        {
            ["msgtype"] = "markdown",
            ["markdown"] = new JsonObject { ["content"] = content }
        };
        var json = await PostJsonAsync(c.Url.Trim(), body, ct).ConfigureAwait(false);
        EnsureCode(json, "errcode", 0);
    }

    // ------------------------------------------------------------------ DingTalk

    public static string DingTalkSignedUrl(string url, string secret, long timestampMs)
    {
        if (string.IsNullOrWhiteSpace(secret)) return url;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret.Trim()));
        var sign = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestampMs}\n{secret.Trim()}")));
        var sep = url.Contains('?') ? '&' : '?';
        return $"{url}{sep}timestamp={timestampMs}&sign={Uri.EscapeDataString(sign)}";
    }

    private async Task SendDingTalkAsync(NotificationChannelConfig c, NotificationMessage message, CancellationToken ct)
    {
        Require(c.Url, "webhook URL");
        var url = DingTalkSignedUrl(c.Url.Trim(), c.Secret, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var body = new JsonObject
        {
            ["msgtype"] = "markdown",
            ["markdown"] = new JsonObject
            {
                ["title"] = message.Title,
                ["text"] = $"### {message.Title}\n\n{message.Markdown.Replace("\n", "\n\n")}"
            }
        };
        var json = await PostJsonAsync(url, body, ct).ConfigureAwait(false);
        EnsureCode(json, "errcode", 0);
    }

    // ------------------------------------------------------------------ Feishu / Lark

    public static string FeishuSign(string secret, long timestampSeconds)
    {
        // Feishu signs with the string "timestamp\nsecret" as the HMAC key over an empty message.
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes($"{timestampSeconds}\n{secret.Trim()}"));
        return Convert.ToBase64String(hmac.ComputeHash(Array.Empty<byte>()));
    }

    private async Task SendFeishuAsync(NotificationChannelConfig c, NotificationMessage message, CancellationToken ct)
    {
        Require(c.Url, "webhook URL");
        var template = message.Outcome switch
        {
            "Succeeded" => "green",
            "Cancelled" => "orange",
            "Test" or "Started" => "blue",
            _ => "red"
        };
        var body = new JsonObject
        {
            ["msg_type"] = "interactive",
            ["card"] = new JsonObject
            {
                ["header"] = new JsonObject
                {
                    ["template"] = template,
                    ["title"] = new JsonObject { ["tag"] = "plain_text", ["content"] = message.Title }
                },
                ["elements"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["tag"] = "div",
                        ["text"] = new JsonObject { ["tag"] = "lark_md", ["content"] = message.Markdown }
                    }
                }
            }
        };
        if (!string.IsNullOrWhiteSpace(c.Secret))
        {
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            body["timestamp"] = ts.ToString();
            body["sign"] = FeishuSign(c.Secret, ts);
        }
        var json = await PostJsonAsync(c.Url.Trim(), body, ct).ConfigureAwait(false);
        EnsureCode(json, "code", 0, alsoAccept: "StatusCode");
    }

    // ------------------------------------------------------------------ Bark

    private async Task SendBarkAsync(NotificationChannelConfig c, NotificationMessage message, CancellationToken ct)
    {
        Require(c.Token, "device key");
        var server = string.IsNullOrWhiteSpace(c.Url) ? DefaultBarkServer : c.Url.Trim().TrimEnd('/');
        var body = new JsonObject
        {
            ["device_key"] = c.Token.Trim(),
            ["title"] = message.Title,
            ["body"] = message.Text,
            ["group"] = "OK-Manager"
        };
        if (message.IsFailure) body["level"] = "timeSensitive";
        var json = await PostJsonAsync(server + "/push", body, ct).ConfigureAwait(false);
        EnsureCode(json, "code", 200);
    }

    // ------------------------------------------------------------------ OneBot (QQ)

    /// <summary>The OneBot v11 send_msg endpoint for an HTTP API base address such as http://127.0.0.1:3000.</summary>
    public static string OneBotSendUrl(string address)
    {
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException(Loc.Get("Notify_OneBotInvalidUrl"));

        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/send_msg", StringComparison.OrdinalIgnoreCase))
            path += "/send_msg";
        return new UriBuilder(uri) { Path = path }.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Sends the plain-text message to every QQ number and group through a OneBot v11 HTTP API
    /// (same approach as BetterGI's OneBotNotifier). Each target is tried; failures are reported together.
    /// </summary>
    private async Task SendOneBotAsync(NotificationChannelConfig c, NotificationMessage message, CancellationToken ct)
    {
        var url = OneBotSendUrl(c.Url);
        var users = SplitAddresses(c.QqUserIds);
        var groups = SplitAddresses(c.QqGroupIds);
        if (users.Count == 0 && groups.Count == 0)
            throw new ArgumentException(Loc.Get("Notify_OneBotInvalidRecipient"));

        var text = Clip($"{message.Title}\n{message.Text}", OneBotMaxChars);
        var targets = users.Select((id, i) => (Type: "private", Key: "user_id", Id: id, Index: i + 1))
            .Concat(groups.Select((id, i) => (Type: "group", Key: "group_id", Id: id, Index: i + 1)));

        var errors = new List<string>();
        foreach (var target in targets)
        {
            // Identify the field and position only. These diagnostics are included in exported logs.
            var label = $"{target.Key} #{target.Index}";
            if (!long.TryParse(target.Id, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                errors.Add($"{label}: {Loc.Get("Notify_OneBotInvalidRecipient")}");
                continue;
            }
            try
            {
                var error = await PostOneBotAsync(url, c.Token, target.Type, target.Key, id, text, ct).ConfigureAwait(false);
                if (error is not null) errors.Add($"{label}: {error}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{label}: {Loc.Format("Notify_OneBotRequestFailed", ex.GetType().Name)}");
            }
        }
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("; ", errors));
    }

    private async Task<string?> PostOneBotAsync(string url, string token, string messageType, string idKey, long id, string text, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["message_type"] = messageType,
            [idKey] = id,
            ["message"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["data"] = new JsonObject { ["text"] = text }
            })
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent(body) };
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Trim());
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        // A proxy or the wrong port may return an HTML page with HTTP 200. Never log raw responses
        // or provider messages, which can echo QQ numbers and credentials.
        if (!response.IsSuccessStatusCode) return $"HTTP {(int)response.StatusCode}";
        var invalid = Loc.Get("Notify_OneBotInvalidResponse");
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return invalid;
            var hasCode = root.TryGetProperty("retcode", out var code);
            if (hasCode)
            {
                if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var value)) return invalid;
                if (value != 0) return $"retcode={value}";
            }
            if (!root.TryGetProperty("status", out var status)) return hasCode ? null : invalid;
            if (status.ValueKind != JsonValueKind.String) return invalid;
            if (string.Equals(status.GetString(), "failed", StringComparison.OrdinalIgnoreCase)) return "status=failed";
            return string.Equals(status.GetString(), "ok", StringComparison.OrdinalIgnoreCase) ? null : invalid;
        }
        catch (JsonException) { return invalid; }
    }

    // ------------------------------------------------------------------ Discord

    private async Task SendDiscordAsync(NotificationChannelConfig c, NotificationMessage message, bool includeReports, CancellationToken ct)
    {
        Require(c.Url, "webhook URL");
        var color = message.Outcome switch
        {
            "Succeeded" => 0x16A34A,
            "Cancelled" => 0xD97706,
            "Test" or "Started" => 0x2563EB,
            _ => 0xDC2626
        };
        var payload = new JsonObject
        {
            ["username"] = "OK-Manager",
            ["embeds"] = new JsonArray
            {
                new JsonObject
                {
                    ["title"] = Clip(message.Title, 250),
                    ["description"] = Clip(message.Markdown, DiscordEmbedMax),
                    ["color"] = color,
                    ["timestamp"] = DateTimeOffset.UtcNow.ToString("o")
                }
            }
        };

        var files = new List<NotificationAttachment>();
        if (includeReports)
        {
            long total = 0;
            foreach (var a in message.Attachments.Take(DiscordMaxFiles))
            {
                if (total + a.Content.Length > DiscordMaxUploadBytes) break;
                total += a.Content.Length;
                files.Add(a);
            }
        }

        HttpContent content;
        if (files.Count == 0)
        {
            content = JsonContent(payload);
        }
        else
        {
            var multipart = new MultipartFormDataContent();
            multipart.Add(new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), "payload_json");
            for (var i = 0; i < files.Count; i++)
            {
                var part = new ByteArrayContent(files[i].Content);
                part.Headers.ContentType = new MediaTypeHeaderValue(files[i].MediaType);
                multipart.Add(part, $"files[{i}]", files[i].FileName);
            }
            content = multipart;
        }

        using (content)
        using (var response = await _http.PostAsync(c.Url.Trim(), content, ct).ConfigureAwait(false))
        {
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ Custom webhook

    /// <summary>Fills {placeholders} in the template; inside a JSON template values are JSON-escaped.</summary>
    public static (string Body, bool IsJson) RenderTemplate(string template, NotificationMessage message, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(template)) template = DefaultWebhookTemplate;
        var vars = new Dictionary<string, string>
        {
            ["title"] = message.Title,
            ["content"] = message.Text,
            ["markdown"] = message.Markdown,
            ["html"] = message.Html,
            ["short"] = message.Short,
            ["outcome"] = message.Outcome,
            ["datetime"] = now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["date"] = now.ToString("yyyy-MM-dd"),
            ["time"] = now.ToString("HH:mm:ss")
        };

        string Fill(string s, Func<string, string> encode)
        {
            foreach (var (k, v) in vars) s = s.Replace("{" + k + "}", encode(v));
            return s;
        }

        try
        {
            var node = JsonNode.Parse(template);
            return (Replace(node)?.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null", true);
        }
        catch (JsonException)
        {
            // Not JSON: fill as text, escaping values in case it is JSON once filled (e.g. a number placeholder).
            var escaped = Fill(template, v => JsonEncodedText.Encode(v, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString());
            try
            {
                JsonNode.Parse(escaped);
                return (escaped, true);
            }
            catch (JsonException)
            {
                return (Fill(template, v => v), false);
            }
        }

        JsonNode? Replace(JsonNode? n) => n switch
        {
            JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, Replace(kv.Value)))),
            JsonArray a => new JsonArray(a.Select(Replace).ToArray()),
            JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(Fill(s, x => x)),
            _ => n?.DeepClone()
        };
    }

    private async Task SendWebhookAsync(NotificationChannelConfig c, NotificationMessage message, CancellationToken ct)
    {
        Require(c.Url, "webhook URL");
        var (body, isJson) = RenderTemplate(c.Template, message, DateTime.Now);
        var url = c.Url.Trim();

        HttpRequestMessage request;
        if (string.Equals(c.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            var query = new List<string>();
            if (isJson && JsonNode.Parse(body) is JsonObject obj)
            {
                foreach (var kv in obj)
                {
                    var value = kv.Value is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : kv.Value?.ToJsonString() ?? string.Empty;
                    query.Add($"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(value)}");
                }
            }
            else
            {
                query.Add("message=" + Uri.EscapeDataString(body));
            }
            var sep = url.Contains('?') ? '&' : '?';
            request = new HttpRequestMessage(HttpMethod.Get, url + sep + string.Join("&", query));
        }
        else
        {
            request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, isJson ? "application/json" : "text/plain")
            };
        }

        if (!string.IsNullOrWhiteSpace(c.Headers))
        {
            var headers = JsonNode.Parse(c.Headers) as JsonObject
                ?? throw new ArgumentException("Headers must be a JSON object.");
            foreach (var kv in headers)
            {
                var value = kv.Value?.ToString() ?? string.Empty;
                if (request.Content is not null && kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(value);
                else if (!request.Headers.TryAddWithoutValidation(kv.Key, value))
                    request.Content?.Headers.TryAddWithoutValidation(kv.Key, value);
            }
        }

        using (request)
        using (var response = await _http.SendAsync(request, ct).ConfigureAwait(false))
        {
            var text = await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            var failure = BodyFailure(text, url);
            if (failure is not null) throw new InvalidOperationException($"Rejected by server: {failure}");
        }
    }

    /// <summary>
    /// Robot platforms answer HTTP 200 even when they refuse a message; finds that refusal in the body.
    /// </summary>
    public static string? BodyFailure(string text, string url)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { return null; }
        if (node is not JsonObject body) return null;

        if (TryInt(body["errcode"], out var errcode) && errcode != 0) return $"errcode={errcode}";
        if (body["status"] is JsonValue st && st.TryGetValue<string>(out var status) && status.Equals("failed", StringComparison.OrdinalIgnoreCase))
            return "status=failed";
        var host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : string.Empty;
        if ((host.EndsWith("feishu.cn") || host.EndsWith("larksuite.com")) && TryInt(body["code"], out var code) && code != 0)
            return $"code={code}";
        return null;
    }

    // ------------------------------------------------------------------ helpers

    private static StringContent JsonContent(JsonNode body) =>
        new(body.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            Encoding.UTF8, "application/json");

    private async Task<JsonObject?> PostJsonAsync(string url, JsonNode body, CancellationToken ct)
    {
        using var content = JsonContent(body);
        using var response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
        var text = await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static async Task<string> EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {Clip(text, 300)}");
        return text;
    }

    private static void EnsureCode(JsonObject? json, string field, int expected, string? alsoAccept = null)
    {
        if (json is null) return;
        var node = json[field] ?? (alsoAccept is null ? null : json[alsoAccept]);
        if (node is null) return;
        if (TryInt(node, out var code) && code != expected)
        {
            var msg = json["message"] ?? json["msg"] ?? json["errmsg"] ?? json["info"];
            throw new InvalidOperationException($"{field}={code}" + (msg is null ? string.Empty : $": {msg}"));
        }
    }

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue(out int i)) { value = i; return true; }
        if (v.TryGetValue(out long l)) { value = (int)l; return true; }
        return false;
    }

    private static void Require(string value, string what)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"Missing {what}.");
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static string ClipUtf8(string s, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(s) <= maxBytes) return s;
        var sb = new StringBuilder();
        var used = 3; // the ellipsis
        foreach (var rune in s.EnumerateRunes())
        {
            used += rune.Utf8SequenceLength;
            if (used > maxBytes) break;
            sb.Append(rune.ToString());
        }
        return sb.Append('…').ToString();
    }
}
