using System.Net;
using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

public sealed class NotificationOptions
{
    public string AdminEmail { get; set; } = "";
    public SmtpOptions Smtp { get; set; } = new();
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

public sealed record NotificationDeliveryResult(bool Sent, bool IsConfigured, string? Error = null);

public interface IAdminNotificationSender
{
    Task<NotificationDeliveryResult> SendAsync(string subject, string body, CancellationToken cancellationToken);
}

public sealed class SmtpAdminNotificationSender(IOptions<NotificationOptions> options, ILogger<SmtpAdminNotificationSender> logger) : IAdminNotificationSender
{
    public async Task<NotificationDeliveryResult> SendAsync(string subject, string body, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.AdminEmail) || string.IsNullOrWhiteSpace(settings.Smtp.Host) || string.IsNullOrWhiteSpace(settings.Smtp.From))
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
            using var message = new MailMessage(settings.Smtp.From, settings.AdminEmail, subject, body)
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
            var result = await sender.SendAsync(message.Subject, message.Body, cancellationToken);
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
