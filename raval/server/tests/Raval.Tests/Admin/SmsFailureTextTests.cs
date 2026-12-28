using System.Net;
using Raval.Core.Settings;
using Raval.Modules.Notifications;

namespace Raval.Tests.Admin;

/// <summary>
/// An SMS the gateway refuses is recorded with a Persian reason the notification operations page shows as is: the
/// gateway's status in Persian digits («درگاه پیامک پاسخ ۵۰۰ داد.»), like the other failures people read.
/// </summary>
public class SmsFailureTextTests
{
    /// <summary>A gateway answering every request with this status.</summary>
    private sealed class Gateway(HttpStatusCode status) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("<html>error</html>") });
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "درگاه پیامک پاسخ ۵۰۰ داد.", false)]
    [InlineData(HttpStatusCode.Forbidden, "درگاه پیامک پاسخ ۴۰۳ داد.", true)]
    public async Task ARefusalNamesTheGatewaysStatusWithPersianDigits(HttpStatusCode status, string text, bool permanent)
    {
        var sender = new HttpSmsSender(new Gateway(status));
        var s = new NotificationSettings { SmsUrlTemplate = "https://sms.bank.local/send?to={mobile}&text={text}" };
        var e = await Assert.ThrowsAsync<DeliveryException>(() => sender.Send(s, new NotificationDeliverySettings(), "09120000000", "کار تازه", default));
        Assert.Equal(text, e.Message);
        Assert.Equal(permanent, e.Permanent); // as before: a 4xx is not retried, a 5xx is
    }
}
