namespace Etl.Core.Notifications;

/// <summary>Email notification settings. SmtpHost/Port/credentials are shared across every
/// package (appsettings.Shared.json); OnSuccessRecipients/OnFailureRecipients are NOT -- each
/// package declares its own, in its own appsettings.json.</summary>
public sealed class NotificationOptions
{
    /// <summary>Whether a run's outcome is actually emailed. Off by default, so a lower environment never sends mail
    /// (Notification__SendEmail=true, or Notification:SendEmail in appsettings, turns it on).</summary>
    public bool SendEmail { get; init; } = false;

    public required string SmtpHost { get; init; }
    public int SmtpPort { get; init; } = 25;
    public bool UseSsl { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }

    public required string FromAddress { get; init; }
    public string FromName { get; init; } = "SSIS Rewrite";

    public List<string> OnSuccessRecipients { get; init; } = [];
    public List<string> OnFailureRecipients { get; init; } = [];
}
