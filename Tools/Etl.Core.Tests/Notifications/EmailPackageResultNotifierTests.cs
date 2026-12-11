using Etl.Core.Abstractions;
using Etl.Core.Hosting;
using Etl.Core.Notifications;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Notifications;

public class EmailPackageResultNotifierTests
{
    private static NotificationOptions BaseOptions(bool sendEmail = true) => new()
    {
        SendEmail = sendEmail,
        SmtpHost = "localhost",
        FromAddress = "notifier@example.local",
        OnSuccessRecipients = ["success@example.local"],
        OnFailureRecipients = ["oncall@example.local"],
    };

    private static EmailPackageResultNotifier NewNotifier(NotificationOptions options, FakeSmtpSender sender) =>
        new(Options.Create(options), sender, new PackageIdentity("LoadEmployees"), NullLogger<EmailPackageResultNotifier>.Instance);

    [Fact]
    public async Task NotifyAsync_EmailsTheSuccessRecipients_OnSuccess()
    {
        var sender = new FakeSmtpSender();
        var notifier = NewNotifier(BaseOptions(), sender);
        var result = new PackageResult("LoadEmployees", true, [], TimeSpan.FromSeconds(2), null);

        await notifier.NotifyAsync(result, CancellationToken.None);

        var message = Assert.Single(sender.SentMessages);
        Assert.Contains(message.To, addr => addr.ToString().Contains("success@example.local"));
        Assert.Contains("SUCCESS", message.Subject);
    }

    [Fact]
    public async Task NotifyAsync_EmailsTheFailureRecipients_OnFailure()
    {
        var sender = new FakeSmtpSender();
        var notifier = NewNotifier(BaseOptions(), sender);
        var result = new PackageResult("LoadEmployees", false, [], TimeSpan.FromSeconds(1), new InvalidOperationException("boom"));

        await notifier.NotifyAsync(result, CancellationToken.None);

        var message = Assert.Single(sender.SentMessages);
        Assert.Contains(message.To, addr => addr.ToString().Contains("oncall@example.local"));
        Assert.Contains("FAILURE", message.Subject);
    }

    [Fact]
    public async Task NotifyAsync_SendsNothing_WhenSendEmailIsFalse()
    {
        var sender = new FakeSmtpSender();
        var notifier = NewNotifier(BaseOptions(sendEmail: false), sender);
        var result = new PackageResult("LoadEmployees", true, [], TimeSpan.Zero, null);

        await notifier.NotifyAsync(result, CancellationToken.None);

        Assert.Empty(sender.SentMessages);
    }

    [Fact]
    public void SendEmail_DefaultsToFalse_SoANewPackageNeverMailsByAccident()
    {
        var options = new NotificationOptions { SmtpHost = "localhost", FromAddress = "notifier@example.local" };
        Assert.False(options.SendEmail);
    }

    [Fact]
    public async Task NotifyAsync_SendsNothing_WhenNoRecipientsAreConfiguredForThatOutcome()
    {
        var sender = new FakeSmtpSender();
        var options = BaseOptions();
        options.OnSuccessRecipients.Clear();
        var notifier = NewNotifier(options, sender);
        var result = new PackageResult("LoadEmployees", true, [], TimeSpan.Zero, null);

        await notifier.NotifyAsync(result, CancellationToken.None);

        Assert.Empty(sender.SentMessages);
    }

    [Fact]
    public async Task NotifyAsync_MentionsTheFailureHandlersThatRan_InTheEmailBody()
    {
        var sender = new FakeSmtpSender();
        var notifier = NewNotifier(BaseOptions(), sender);
        var result = new PackageResult("LoadEmployees", false, [], TimeSpan.FromSeconds(1), new InvalidOperationException("boom"))
        {
            FailureHandlersRun = ["SQL_LogOnError"],
        };

        await notifier.NotifyAsync(result, CancellationToken.None);

        var message = Assert.Single(sender.SentMessages);
        Assert.Contains("SQL_LogOnError", message.TextBody);
    }

    [Fact]
    public async Task NotifyAsync_SwallowsASendFailure_SoItNeverMasksThePackagesOwnExitCode()
    {
        var sender = new FakeSmtpSender { ThrowOnSend = new InvalidOperationException("SMTP server unreachable") };
        var notifier = NewNotifier(BaseOptions(), sender);
        var result = new PackageResult("LoadEmployees", true, [], TimeSpan.Zero, null);

        var exception = await Record.ExceptionAsync(() => notifier.NotifyAsync(result, CancellationToken.None));

        Assert.Null(exception);
    }
}
