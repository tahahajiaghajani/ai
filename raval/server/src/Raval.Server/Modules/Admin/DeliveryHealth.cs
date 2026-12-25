using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Core.Settings;
using Delivery = Raval.Modules.Notifications.NotificationDeliverySettings;

namespace Raval.Modules.Admin;

/// <summary>A notification channel as the health page and the alerts see it: on or off, and — when deliveries on it failed
/// with none going since — how many, since when, the newest error and the outbound.allowLocal entries its host needs
/// when the guard refused it.</summary>
public sealed record ChannelHealth(string Channel, bool On, int Failed, DateTime? Since, string? Error, IReadOnlyList<string> Entries)
{
    /// <summary>«ایمیل» or «پیامک».</summary>
    public string Name => Channel == "sms" ? "پیامک" : "ایمیل";

    public bool Failing => On && Failed > 0;

    /// <summary>The Persian text of the health check and the alert.</summary>
    public string Message
    {
        get
        {
            if (!On) return $"ارسال {Name} خاموش است.";
            if (!Failing) return $"ارسال {Name} ناموفقی ندارد.";
            var count = PersianText.ToPersianDigits(Math.Min(Failed, DeliveryHealth.CountCap).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var text = $"از {Jalali.Format(Since!.Value, true, true)} {(Failed > DeliveryHealth.CountCap ? "بیش از " + count : count)} {Name} "
                + $"فرستاده نشد و هیچ {Name}ی پس از آن نرفته است؛ آخرین خطا: {Error}";
            if (Entries.Count > 0)
                text += $" اگر این سرویس واقعاً روی همین سرور است، {string.Join("، ", Entries.Select(e => $"«{e}»"))} را در outbound.allowLocal در raval.json بنویسید "
                    + "و سرویس روال را دوباره راه‌اندازی کنید.";
            return text + " پس از رفع مشکل، در «اعلان‌ها ← ارسال آزمایشی» «ارسال اعلان آزمایشی» را بزنید (با هر راهی که روشن است به "
                + (Channel == "sms" ? "شمارهٔ همراه" : "نشانی ایمیل") + $" نمایهٔ خودتان می‌رود) یا با «ارسال مستقیم به یک نشانی» یک {Name} بفرستید: "
                + $"نخستین {Name}ی که برود این هشدار را برطرف می‌کند.";
        }
    }
}

/// <summary>
/// Whether email and SMS reach people. A delivery that fails for good — a host <see cref="OutboundGuard"/> refuses (a
/// relay on this server that raval.json's outbound.allowLocal does not name), a gateway that answers 4xx, an address
/// the mail server refuses — is recorded only in core.notification_deliveries and its job ends without a retry, so
/// nothing else would tell of it: the health page's check «اعلان‌ها» and the alerts <c>notify:email</c> /
/// <c>notify:sms</c> (<see cref="AlertRules.Delivery"/>) tell of a channel that is on and whose deliveries failed with
/// none going since — within a day, and since one of the channel's own settings last changed (<see cref="SettingsOf"/>,
/// in either section: «notifications», «notify_delivery») — quoting the newest error and, for a refused host, the entries
/// outbound.allowLocal needs (<see cref="OutboundHosts"/>). What shows the channel works again resolves it: a delivery
/// that goes (a real notification, or «ارسال اعلان آزمایشی», which goes on every channel that is on:
/// <see cref="Raval.Modules.Notifications.NotificationsModule.TestKind"/>) or a direct test send that goes (its audit
/// event, <see cref="Raval.Modules.Notifications.NotificationsModule.TestSentAction"/>).
/// </summary>
public static class DeliveryHealth
{
    public static readonly string[] Channels = ["email", "sms"];

    /// <summary>The failures counted at most: past it the check says «بیش از …» — a day of failures at a bank's volume is
    /// never read whole.</summary>
    public const int CountCap = 1000;

    /// <summary>
    /// A channel's failures since it last worked: how many (up to one past <see cref="CountCap"/>), since when and the
    /// newest one's error. Each read is a short range of the channel's entries of <c>notification_deliveries_channel_idx</c>
    /// (migration 0509), read in its order — the newest delivery that went, then the failures after it: counted up to the
    /// cap, the oldest and the newest —, never the day's failures sorted. The channel is bound (<see cref="Args"/>), so the
    /// plan is made for it.
    /// </summary>
    internal const string FailingSql = """
        with w as materialized (
          select greatest(now() - interval '1 day',
            (select d.updated_at from core.notification_deliveries d
             where d.status = 'sent' and d.channel = @channel and d.updated_at > now() - interval '1 day'
             order by d.updated_at desc, d.notification_id desc limit 1),
            (select max(a.at) from core.audit_log a
             where a.action = @tested and a.at > now() - interval '1 day' and a.details->>'channel' = @channel and a.details->>'ok' = 'true'),
            (select max(h.changed_at) from core.settings_history h
             where h.key in ('notifications', 'notify_delivery') and h.changed_at > now() - interval '1 day'
               and exists (select 1 from jsonb_array_elements(coalesce(h.changes, '[]'::jsonb)) c where c->>'field' = any(@fields)))) as after)
        select (select count(*) from (select 1 from core.notification_deliveries d
                  where d.status = 'failed' and d.channel = @channel and d.updated_at > (select after from w)
                  order by d.updated_at desc, d.notification_id desc limit @cap + 1) x)::int as failed,
               (select d.updated_at from core.notification_deliveries d
                where d.status = 'failed' and d.channel = @channel and d.updated_at > (select after from w)
                order by d.updated_at, d.notification_id limit 1) as since,
               (select d.last_error from core.notification_deliveries d
                where d.status = 'failed' and d.channel = @channel and d.updated_at > (select after from w)
                order by d.updated_at desc, d.notification_id desc limit 1) as error
        """;

    internal static object Args(string channel) =>
        new { channel, tested = Raval.Modules.Notifications.NotificationsModule.TestSentAction, cap = CountCap, fields = SettingsOf(channel) };

    /// <summary>
    /// The settings of a channel, as core.settings_history names their fields: a save that changed one of them (a version
    /// of the settings) starts the channel's count again. A save that changed none of them — nothing at all, the other
    /// channel's settings, the email footer, the quiet hours — does not: nothing went, and the cause is still there.
    /// </summary>
    internal static string[] SettingsOf(string channel) => channel == "sms"
        ?
        [
            F(nameof(NotificationSettings.SmsEnabled)), F(nameof(NotificationSettings.SmsUrlTemplate)), F(nameof(NotificationSettings.SmsMethod)),
            F(nameof(NotificationSettings.SmsApiKey)), F(nameof(Delivery.SmsBodyTemplate)), F(nameof(Delivery.SmsContentType)),
            F(nameof(Delivery.SmsApiKeyHeader)), F(nameof(Delivery.SmsSuccessText)), F(nameof(Delivery.SmsMaxLength)), F(nameof(Delivery.TimeoutSeconds)),
        ]
        :
        [
            F(nameof(NotificationSettings.EmailEnabled)), F(nameof(NotificationSettings.SmtpHost)), F(nameof(NotificationSettings.SmtpPort)),
            F(nameof(NotificationSettings.SmtpSsl)), F(nameof(NotificationSettings.SmtpUser)), F(nameof(NotificationSettings.SmtpPassword)),
            F(nameof(NotificationSettings.FromAddress)), F(nameof(NotificationSettings.FromName)), F(nameof(Delivery.EmailAttachments)),
            F(nameof(Delivery.EmailAttachmentMaxMb)), F(nameof(Delivery.TimeoutSeconds)),
        ];

    private static string F(string property) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(property);

    public static async Task<List<ChannelHealth>> Of(Db db, NotificationSettings ns, OutboundGuard? guard, CancellationToken ct)
    {
        var list = new List<ChannelHealth>();
        foreach (var channel in Channels)
        {
            var on = channel == "email" ? Raval.Modules.Notifications.DeliveryChannels.EmailOn(ns) : Raval.Modules.Notifications.DeliveryChannels.SmsOn(ns);
            var f = on ? await db.One<(int Failed, DateTime? Since, string? Error)>(FailingSql, Args(channel), ct) : default;
            if (f.Failed == 0)
            {
                list.Add(new(channel, on, 0, null, null, []));
                continue;
            }
            IReadOnlyList<string> entries = [];
            // a host the guard refused: the entries that would open it (its addresses looked up within a few seconds)
            if (guard is not null && f.Error?.Contains("outbound.allowLocal", StringComparison.Ordinal) == true
                && (channel == "email" ? OutboundHosts.Smtp(ns) : OutboundHosts.SmsGateway(ns)) is { } host)
            {
                using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
                soon.CancelAfter(TimeSpan.FromSeconds(5));
                try { entries = [.. (await OutboundHosts.Check(guard, [host], soon.Token)).SelectMany(r => r.Entries).Distinct()]; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            list.Add(new(channel, true, f.Failed, f.Since, f.Error, entries));
        }
        return list;
    }
}
