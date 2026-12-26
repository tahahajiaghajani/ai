using Raval.Core.Access;
using Raval.Core.Settings;

namespace Raval.Modules.Automation;

/// <summary>Automation rules (settings section "automation"). Webhook hosts come from the process settings'
/// connector allow-list (ProcessSettings.ConnectorAllowedHosts) — one list for everything that leaves the server.</summary>
[SettingsSection("automation", Perm.ManageIntegrations)]
public sealed class AutomationSettings
{
    /// <summary>Master switch: off = events are passed over and no rule runs.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>How often the outbox is read when idle (seconds).</summary>
    public int DispatchSeconds { get; set; } = 3;
    /// <summary>A chain of rules triggering rules stops after this many runs (at most 3).</summary>
    public int MaxChainDepth { get; set; } = 3;
    /// <summary>Default «runs of one rule per record per hour» for new rules.</summary>
    public int DefaultRateLimit { get; set; } = 10;
    /// <summary>Runs of one rule in any hour over all records (slows loops through processes and imports down): runs over
    /// it are not dropped, they wait in line, oldest first, and run as the trailing hour has room (never more than this
    /// many in an hour); later events queue behind them and the rule's owner is told. Raised, it lets the waiting runs
    /// through at once.</summary>
    public int MaxRunsPerRulePerHour { get; set; } = 1000;
    /// <summary>Records a schedule handles per round (the rest follow in the next minutes).</summary>
    public int ScheduleBatch { get; set; } = 500;
    /// <summary>People one notify action may reach.</summary>
    public int MaxRecipients { get; set; } = 200;
    public int KeepRunsDays { get; set; } = 180;
    public int KeepSkippedRunsDays { get; set; } = 30;
    /// <summary>When set, every webhook carries X-Raval-Signature: sha256=HMAC(body) so the receiver can verify it.</summary>
    [Secret] public string? WebhookSigningSecret { get; set; }

    public const int WebhookTimeoutSeconds = 10;
    public const int HardMaxDepth = 3;
    public int Depth => Math.Clamp(MaxChainDepth, 1, HardMaxDepth);
}
