using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Core.Settings;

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
            var text = $"از {Jalali.Format(Since!.Value, true, true)} {PersianText.ToPersianDigits(Failed.ToString(System.Globalization.CultureInfo.InvariantCulture))} {Name} "
                + $"فرستاده نشد و هیچ {Name}ی پس از آن نرفته است؛ آخرین خطا: {Error}";
            if (Entries.Count > 0)
                text += $" اگر این سرویس واقعاً روی همین سرور است، {string.Join("، ", Entries.Select(e => $"«{e}»"))} را در outbound.allowLocal در raval.json بنویسید "
                    + "و سرویس روال را دوباره راه‌اندازی کنید.";
            return text + " پس از رفع مشکل، در «اعلان‌ها ← ارسال آزمایشی» «ارسال اعلان آزمایشی» را بزنید.";
        }
    }
}

/// <summary>
/// Whether email and SMS reach people. A delivery that fails for good — a host <see cref="OutboundGuard"/> refuses (a
/// relay on this server that raval.json's outbound.allowLocal does not name), a gateway that answers 4xx, an address
/// the mail server refuses — is recorded only in core.notification_deliveries and its job ends without a retry, so
/// nothing else would tell of it: the health page's check «اعلان‌ها» and the alerts <c>notify:email</c> /
/// <c>notify:sms</c> (<see cref="AlertRules.Delivery"/>) tell of a channel that is on and whose deliveries failed with
/// none going since — within a day, and since the notification settings were last saved — quoting the newest error
/// and, for a refused host, the entries outbound.allowLocal needs (<see cref="OutboundHosts"/>). A delivery that goes
/// (a real notification: «ارسال اعلان آزمایشی») resolves it.
/// </summary>
public static class DeliveryHealth
{
    public static readonly string[] Channels = ["email", "sms"];

    public static async Task<List<ChannelHealth>> Of(Db db, NotificationSettings ns, OutboundGuard? guard, CancellationToken ct)
    {
        var failing = (await db.Query<(string Channel, int Failed, DateTime Since, string? Error)>("""
            with went as (
              select channel, max(updated_at) as at from core.notification_deliveries
              where status = 'sent' and updated_at > now() - interval '1 day' group by channel)
            select d.channel, count(*)::int, min(d.updated_at), (array_agg(d.last_error order by d.updated_at desc, d.notification_id desc))[1]
            from core.notification_deliveries d left join went w on w.channel = d.channel
            where d.status = 'failed' and d.updated_at > now() - interval '1 day' and (w.at is null or d.updated_at > w.at)
              and d.updated_at > coalesce((select updated_at from core.settings where key = 'notifications'), '-infinity'::timestamptz)
            group by d.channel
            """, ct: ct)).ToDictionary(x => x.Channel);
        var list = new List<ChannelHealth>();
        foreach (var channel in Channels)
        {
            var on = channel == "email"
                ? ns.EmailEnabled && !string.IsNullOrWhiteSpace(ns.SmtpHost)
                : ns.SmsEnabled && !string.IsNullOrWhiteSpace(ns.SmsUrlTemplate);
            if (!on || !failing.TryGetValue(channel, out var f))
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
