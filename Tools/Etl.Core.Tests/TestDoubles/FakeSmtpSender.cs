using Etl.Core.Notifications;
using MimeKit;

namespace Etl.Core.Tests.TestDoubles;

/// <summary>Records what EmailPackageResultNotifier tried to send, instead of connecting to a
/// real SMTP server. Set ThrowOnSend to make the "server unreachable" path exercisable too.</summary>
public sealed class FakeSmtpSender : ISmtpSender
{
    public List<MimeMessage> SentMessages { get; } = [];
    public Exception? ThrowOnSend { get; set; }

    public Task SendAsync(MimeMessage message, NotificationOptions options, CancellationToken ct)
    {
        if (ThrowOnSend is not null) throw ThrowOnSend;

        SentMessages.Add(message);
        return Task.CompletedTask;
    }
}
