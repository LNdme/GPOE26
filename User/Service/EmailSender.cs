using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Options;

namespace User.Service;

public sealed class EmailOptions
{
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 587;
    public string? SmtpUser { get; set; }
    public string? SmtpPassword { get; set; }
    public bool UseSsl { get; set; } = true;
    public string FromAddress { get; set; } = "no-reply@gpoe26.local";
    public string FromName { get; set; } = "GPOE26";
    public string PublicBaseUrl { get; set; } = "http://localhost:5000";
}

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string textBody, CancellationToken ct = default);
}

/// <summary>
/// Envoi d'e-mails transactionnels (lot B12) : utilise SMTP dès que <see cref="EmailOptions.SmtpHost"/> est configuré,
/// sinon journalise l'envoi de façon sûre (sans bloquer le développement local).
/// </summary>
public sealed class SmtpOrLoggingEmailSender(
    IOptions<EmailOptions> options,
    ILogger<SmtpOrLoggingEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string textBody, CancellationToken ct = default)
    {
        var cfg = options.Value;
        if (string.IsNullOrWhiteSpace(cfg.SmtpHost))
        {
            logger.LogInformation("Email (mode journalisation, SMTP non configuré) -> {To} | {Subject}", to, subject);
            return;
        }

        using var message = new MailMessage
        {
            From = new MailAddress(cfg.FromAddress, cfg.FromName),
            Subject = subject,
            Body = textBody,
            IsBodyHtml = false
        };
        message.To.Add(to);

        using var client = new SmtpClient(cfg.SmtpHost, cfg.SmtpPort)
        {
            EnableSsl = cfg.UseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (!string.IsNullOrWhiteSpace(cfg.SmtpUser))
            client.Credentials = new NetworkCredential(cfg.SmtpUser, cfg.SmtpPassword ?? "");

        await client.SendMailAsync(message, ct);
    }
}
