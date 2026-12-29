using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;

namespace UmbracoPrism.Core.IntegrationTests;

/// <summary>
/// Umbraco's own emails (password resets, user invites) still work on a site with Prism installed.
/// Umbraco is compiled against one MailKit major, and Prism's package reference can replace it with
/// another that builds but fails when the first email is sent.
/// </summary>
[Collection(BootedTestSite.Name)]
public sealed class UmbracoEmailTests(TestSiteFactory factory)
{
    [Fact]
    public async Task Umbraco_can_send_an_email()
    {
        var subject = $"check-{Guid.NewGuid():N}";
        var sender = factory.Services.GetRequiredService<IEmailSender>();

        await sender.SendAsync(new EmailMessage("from@example.test", "to@example.test", subject, "<p>body</p>", true), "check", enableNotification: false, expires: null);

        Directory.GetFiles(factory.MailPickupDirectory, "*.eml").Select(File.ReadAllText)
            .Should().ContainSingle(mail => mail.Contains(subject));
    }
}
