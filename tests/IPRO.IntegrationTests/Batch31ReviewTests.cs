using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.Email;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the sweeps of 2026-12-10, batch 31: what the independent reviews of the batch added.
//   X02-02  the PayPal notice address counts the posts PayPal does not vouch for, per address
//   X05-07  the password-reset job is tried again when the email service says "not right now"
public class Batch31ReviewTests
{
    // ---- X02-02 ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Posts_PayPal_does_not_vouch_for_are_counted_per_address_and_refused_before_PayPal_is_asked()
    {
        var billing = DispatchProxy.Create<IBillingService, AnsweringBilling>();
        var answers = (AnsweringBilling)(object)billing;
        var stranger = IPAddress.Parse("198.18.31." + Random.Shared.Next(2, 250));

        // The allowance is answered 401 each time, as before.
        for (var i = 0; i <= MissLimit.WrongSecretsAMinute; i++)
            Assert.IsType<UnauthorizedResult>(await Post(billing, stranger));
        var asked = answers.Calls;
        Assert.Equal(MissLimit.WrongSecretsAMinute + 1, asked);

        // Past it: 429, and the billing service (which is what asks PayPal) is not reached.
        var refused = Assert.IsType<ContentResult>(await Post(billing, stranger));
        Assert.Equal(StatusCodes.Status429TooManyRequests, refused.StatusCode);
        Assert.Equal(asked, answers.Calls);

        // Another address is served as ever.
        Assert.IsType<UnauthorizedResult>(await Post(billing, IPAddress.Parse("198.18.32." + Random.Shared.Next(2, 250))));
    }

    [Fact]
    public async Task A_genuine_notice_is_never_counted_however_many_arrive_from_one_address()
    {
        var billing = DispatchProxy.Create<IBillingService, AnsweringBilling>();
        ((AnsweringBilling)(object)billing).Genuine = true;
        var paypal = IPAddress.Parse("198.18.33." + Random.Shared.Next(2, 250));

        for (var i = 0; i < MissLimit.WrongSecretsAMinute * 4; i++)
            Assert.IsType<OkResult>(await Post(billing, paypal));
        Assert.False(MissLimit.IsOver(MissLimit.KeyFor(BillingController.WebhookDoor, Context(paypal, "{}")), MissLimit.WrongSecretsAMinute, DateTime.UtcNow));
    }

    private static Task<IActionResult> Post(IBillingService billing, IPAddress from)
    {
        var controller = new BillingController(billing, null!, new ConfigurationBuilder().Build(), null!, null!, NullLogger<BillingController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = Context(from, "{\"event_type\":\"PAYMENT.SALE.COMPLETED\"}") }
        };
        return controller.Webhook();
    }

    private static DefaultHttpContext Context(IPAddress from, string body)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = from;
        context.Request.Method = "POST";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return context;
    }

    // The billing service as the controller sees it: it says whether PayPal vouched for the notice.
    public class AnsweringBilling : DispatchProxy
    {
        public bool Genuine { get; set; }
        public int Calls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IBillingService.HandleWebhookAsync))
                throw new NotSupportedException(targetMethod?.Name);
            Calls++;
            return Task.FromResult(Genuine);
        }
    }

    // ---- X05-07 ------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_reset_email_is_tried_again_only_when_the_email_service_says_not_right_now()
    {
        // Not right now: the hourly limit, a busy provider, one that did not answer.
        Assert.True(PasswordResetEmailJob.ShouldTryAgain(EmailSendResult.Deferred(TimeSpan.FromMinutes(3))));
        Assert.True(PasswordResetEmailJob.ShouldTryAgain(EmailSendResult.FailedTransient(EmailSendText.Busy, "429")));
        Assert.True(PasswordResetEmailJob.ShouldTryAgain(EmailSendResult.FailedTransient(EmailSendText.NoAnswer, "timeout")));

        // Sent; refused for good; and a service that is not set up or not allowed to send (staging, a paused sender),
        // which another try a minute later would not change.
        Assert.False(PasswordResetEmailJob.ShouldTryAgain(EmailSendResult.Sent("id-1")));
        Assert.False(PasswordResetEmailJob.ShouldTryAgain(EmailSendResult.Failed(EmailSendText.Refused, "400")));
        Assert.False(PasswordResetEmailJob.ShouldTryAgain(EmailSendResult.FailedTransient(EmailSendText.NotAvailable, "not configured")));
    }
}
