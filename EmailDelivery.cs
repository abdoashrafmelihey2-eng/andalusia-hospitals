using System.Net;
using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

public sealed class NotificationOptions
{
    public string AdminEmail { get; set; } = "";
    public SmtpOptions Smtp { get; set; } = new();
    public TwilioChannelOptions Sms { get; set; } = new();
    public TwilioChannelOptions WhatsApp { get; set; } = new();
}

public sealed class SmtpOptions
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";
    public bool UseSsl { get; set; } = true;
}

public sealed class TwilioChannelOptions
{
    public string AccountSid { get; set; } = "";
    public string AuthToken { get; set; } = "";
    public string From { get; set; } = "";
}

public sealed record NotificationDeliveryResult(bool Sent, bool IsConfigured, string? Error = null);

public interface IAdminNotificationSender
{
    Task<NotificationDeliveryResult> SendAsync(string channel, string? recipient, string subject, string body, CancellationToken cancellationToken);
}

public sealed class SmtpAdminNotificationSender(IOptions<NotificationOptions> options, ILogger<SmtpAdminNotificationSender> logger) : IAdminNotificationSender
{
    private static readonly HttpClient Http = new();

    public Task<NotificationDeliveryResult> SendAsync(string channel, string? recipient, string subject, string body, CancellationToken cancellationToken)
    {
        return string.Equals(channel, "SMS", StringComparison.OrdinalIgnoreCase) || string.Equals(channel, "WhatsApp", StringComparison.OrdinalIgnoreCase)
            ? SendTwilioAsync(channel, recipient, body, cancellationToken)
            : SendEmailAsync(recipient, subject, body, cancellationToken);
    }

    private async Task<NotificationDeliveryResult> SendEmailAsync(string? recipient, string subject, string body, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var destination = string.IsNullOrWhiteSpace(recipient) ? settings.AdminEmail : recipient.Trim();
        if (string.IsNullOrWhiteSpace(destination) || string.IsNullOrWhiteSpace(settings.Smtp.Host) || string.IsNullOrWhiteSpace(settings.Smtp.From))
            return new(false, false, "SMTP is not configured");

        try
        {
            using var client = new SmtpClient(settings.Smtp.Host, settings.Smtp.Port)
            {
                EnableSsl = settings.Smtp.UseSsl,
                Credentials = string.IsNullOrWhiteSpace(settings.Smtp.Username)
                    ? CredentialCache.DefaultNetworkCredentials
                    : new NetworkCredential(settings.Smtp.Username, settings.Smtp.Password),
                Timeout = 10_000
            };
            using var message = new MailMessage(settings.Smtp.From, destination, subject, body)
            {
                IsBodyHtml = false,
                BodyEncoding = System.Text.Encoding.UTF8,
                SubjectEncoding = System.Text.Encoding.UTF8
            };
            await client.SendMailAsync(message, cancellationToken);
            return new(true, true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not send an administrative notification email");
            return new(false, true, ex.Message);
        }
    }

    private async Task<NotificationDeliveryResult> SendTwilioAsync(string channel, string? recipient, string body, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var provider = string.Equals(channel, "WhatsApp", StringComparison.OrdinalIgnoreCase) ? settings.WhatsApp : settings.Sms;
        if (string.IsNullOrWhiteSpace(recipient) || string.IsNullOrWhiteSpace(provider.AccountSid) || string.IsNullOrWhiteSpace(provider.AuthToken) || string.IsNullOrWhiteSpace(provider.From))
            return new(false, false, $"{channel} provider is not configured");

        try
        {
            var to = NormalizeEgyptPhone(recipient);
            if (string.IsNullOrWhiteSpace(to)) return new(false, true, "Invalid recipient phone number");
            var prefix = string.Equals(channel, "WhatsApp", StringComparison.OrdinalIgnoreCase) ? "whatsapp:" : "";
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.twilio.com/2010-04-01/Accounts/{Uri.EscapeDataString(provider.AccountSid)}/Messages.json")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["To"] = prefix + to,
                    ["From"] = provider.From.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? provider.From : prefix + provider.From,
                    ["Body"] = body
                })
            };
            var credentials = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{provider.AccountSid}:{provider.AuthToken}"));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
            using var response = await Http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode) return new(true, true);
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            logger.LogWarning("{Channel} provider rejected a message: {StatusCode} {Detail}", channel, response.StatusCode, detail);
            return new(false, true, $"{channel} provider rejected the message ({(int)response.StatusCode})");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not send {Channel} confirmation", channel);
            return new(false, true, ex.Message);
        }
    }

    private static string? NormalizeEgyptPhone(string value)
    {
        var digits = new string(value.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("0") && digits.Length == 11) return "+20" + digits[1..];
        if (digits.StartsWith("20") && digits.Length == 12) return "+" + digits;
        if (digits.StartsWith("0020") && digits.Length == 14) return "+" + digits[2..];
        return null;
    }
}

public sealed class EmailDeliveryWorker(IServiceScopeFactory scopeFactory, ILogger<EmailDeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try { await DispatchPendingAsync(stoppingToken); }
            catch (Exception ex) { logger.LogError(ex, "Administrative email queue processing failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task DispatchPendingAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HospitalDb>();
        var sender = scope.ServiceProvider.GetRequiredService<IAdminNotificationSender>();
        var now = DateTime.UtcNow;
        var messages = await db.EmailNotifications
            .Where(x => (x.Status == "Queued" || x.Status == "Retry" || x.Status == "WaitingForConfiguration") && x.NextAttemptAt <= now)
            .OrderBy(x => x.CreatedAt)
            .Take(25)
            .ToListAsync(cancellationToken);

        foreach (var message in messages)
        {
            var result = await sender.SendAsync(message.Channel, message.Recipient, message.Subject, message.Body, cancellationToken);
            if (result.Sent)
            {
                message.Status = "Sent";
                message.SentAt = DateTime.UtcNow;
                message.LastError = null;
                continue;
            }

            message.LastError = result.Error;
            if (!result.IsConfigured)
            {
                message.Status = "WaitingForConfiguration";
                message.NextAttemptAt = DateTime.UtcNow.AddMinutes(5);
                continue;
            }

            message.Attempts++;
            message.Status = message.Attempts >= 5 ? "Failed" : "Retry";
            message.NextAttemptAt = DateTime.UtcNow.AddMinutes(Math.Min(30, Math.Pow(2, message.Attempts)));
        }
        if (messages.Count > 0) await db.SaveChangesAsync(cancellationToken);
    }
}
