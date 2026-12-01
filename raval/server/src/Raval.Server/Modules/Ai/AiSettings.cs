using Raval.Core.Access;
using Raval.Core.Settings;

namespace Raval.Modules.Ai;

/// <summary>
/// Runtime settings of the AI platform (core.settings key "ai", edited by people with ManageAi): features,
/// scheduler limits, quotas, timeouts, the bundled runtime's launch options and the sensitive-data rule.
/// Prompt overrides live in ai.prompts (<see cref="AiPrompts"/>). Zero means "from the hardware profile".
/// </summary>
[SettingsSection("ai", Perm.ManageAi)]
public sealed class AiSettings
{
    /// <summary>Master switch: off = every feature takes its non-AI path.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Feature key (e.g. "assistant", "forms.generate") or its area ("forms") → on/off. Missing = on.</summary>
    public Dictionary<string, bool> Features { get; set; } = [];

    // ---------------------------------------------------------------------------------------- scheduler
    /// <summary>Parallel slots of the local chat model (llama-server --parallel); 0 = HardwareProfile.AiSlots.</summary>
    public int Slots { get; set; }
    /// <summary>Slots of every model kept free for people waiting on screen (Interactive).</summary>
    public int ReservedInteractiveSlots { get; set; } = 1;
    /// <summary>Calls of one person running at the same time (more wait in the queue).</summary>
    public int PerUserConcurrency { get; set; } = 2;
    /// <summary>Calls waiting in the queue in total; beyond it new calls are refused with "busy".</summary>
    public int MaxQueue { get; set; } = 200;
    /// <summary>Calls of one person waiting in the queue.</summary>
    public int MaxQueuePerUser { get; set; } = 20;
    /// <summary>An interactive call whose estimated wait is longer is refused at once (the person gets the non-AI path).</summary>
    public int MaxInteractiveWaitSeconds { get; set; } = 120;
    /// <summary>Waiting this long raises a call one priority class (no starvation of lower classes).</summary>
    public int AgingSeconds { get; set; } = 60;
    /// <summary>Lower the parallelism below the slots when the model slows down (AIMD on first-token latency and speed).</summary>
    public bool AdaptiveConcurrency { get; set; } = true;
    /// <summary>First-token latency above this (and well above the uncontended latency) counts as overload.</summary>
    public int TargetFirstTokenMs { get; set; } = 8000;
    /// <summary>Generation speed per answer below this counts as overload.</summary>
    public double MinTokensPerSecond { get; set; } = 2;
    /// <summary>Embedding texts sent in one request (calls of several people are merged up to this size).</summary>
    public int EmbedBatchSize { get; set; } = 32;

    // ---------------------------------------------------------------------------------------- quotas
    /// <summary>Tokens (in + out) one person may use per Tehran day; 0 = unlimited. System work is not counted.</summary>
    public long DailyTokenQuota { get; set; } = 300_000;

    // ---------------------------------------------------------------------------------------- timeouts (queue + answer)
    public int InteractiveTimeoutSeconds { get; set; } = 180;
    public int StandardTimeoutSeconds { get; set; } = 600;
    public int BackgroundTimeoutSeconds { get; set; } = 1800;
    public int BulkTimeoutSeconds { get; set; } = 3600;
    /// <summary>A model that sends nothing for this long is treated as failed (fallback to the next provider).</summary>
    public int StallTimeoutSeconds { get; set; } = 120;

    // ---------------------------------------------------------------------------------------- brownout (critical memory pressure)
    public int BrownoutMaxTokens { get; set; } = 512;
    public int BrownoutContextTokens { get; set; } = 3000;

    // ---------------------------------------------------------------------------------------- bundled runtime (llama.cpp)
    /// <summary>auto | cpu | vulkan | cuda</summary>
    public string Backend { get; set; } = "auto";
    /// <summary>Layers on the GPU; -1 = from free video memory.</summary>
    public int GpuLayers { get; set; } = -1;
    /// <summary>Context tokens per slot; 0 = HardwareProfile.AiContext (capped by the model).</summary>
    public int ContextPerSlot { get; set; }
    /// <summary>CPU threads of the chat model; 0 = HardwareProfile.AiThreads.</summary>
    public int Threads { get; set; }
    /// <summary>Start the chat model with the service (otherwise on the first call).</summary>
    public bool PreloadChat { get; set; } = true;
    /// <summary>Unload a model unused for this long (0 = never).</summary>
    public int IdleUnloadMinutes { get; set; } = 20;
    /// <summary>Unload idle models only under memory pressure (otherwise whenever idle).</summary>
    public bool UnloadIdleOnlyUnderPressure { get; set; } = true;
    public int LoadTimeoutSeconds { get; set; } = 600;
    /// <summary>Extra llama-server arguments for every model (e.g. "--jinja", "-fa", "on").</summary>
    public List<string> ExtraArgs { get; set; } = [];

    // ---------------------------------------------------------------------------------------- data protection
    /// <summary>none | redact_external | redact_all: mask national codes, card numbers, Sheba, mobiles and e-mails before
    /// they reach a provider marked external (or any provider).</summary>
    public string SensitiveData { get; set; } = "redact_external";
    /// <summary>Providers marked external (outside the bank's network) are used only when this is on.</summary>
    public bool AllowExternalProviders { get; set; }

    // ---------------------------------------------------------------------------------------- general assistant
    public int AssistantMaxTokens { get; set; } = 1500;
    public int AssistantMaxInputChars { get; set; } = 16000;

    public bool FeatureEnabled(string feature)
    {
        if (!Enabled) return false;
        if (Features.TryGetValue(feature, out var on)) return on;
        if (LegacyFeatureKeys.TryGetValue(feature, out var legacy) && Features.TryGetValue(legacy, out var saved)) return saved;
        var dot = feature.IndexOf('.');
        return dot <= 0 || !Features.TryGetValue(feature[..dot], out var area) || area;
    }

    /// <summary>Switches the settings page saved under earlier keys, which no call sent (current key → earlier key):
    /// an administrator who turned one off meant the feature it was labelled with.</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyFeatureKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["process.case_summary"] = "process.summary",
        ["process.ai_task"] = "process.task",
    };

    public TimeSpan TimeoutFor(Core.Ai.AiPriority p) => TimeSpan.FromSeconds(Math.Max(5, p switch
    {
        Core.Ai.AiPriority.Interactive => InteractiveTimeoutSeconds,
        Core.Ai.AiPriority.Standard => StandardTimeoutSeconds,
        Core.Ai.AiPriority.Background => BackgroundTimeoutSeconds,
        _ => BulkTimeoutSeconds,
    }));

    /// <summary>Every feature AI calls are made for — the exact key of its <c>AiCaller</c> (switches on the admin page,
    /// web <c>FEATURE_LABELS</c>; <c>FeatureKeyTests</c> checks the calls against this list).</summary>
    public static readonly IReadOnlyList<(string Key, string Title)> KnownFeatures =
    [
        ("assistant", "دستیار هوشمند (گفتگو)"),
        ("forms.generate", "ساخت فرم از توضیح"),
        ("forms.extract", "پرکردن فرم از سند"),
        ("process.generate", "ساخت فرایند از توضیح"),
        ("process.case_summary", "خلاصهٔ پرونده"),
        ("process.ai_task", "وظیفهٔ هوش مصنوعی در فرایند"),
        ("docs.ask", "پرسش از اسناد"),
        ("docs.search", "جست‌وجوی معنایی اسناد"),
        ("docs.rerank", "رتبه‌بندی دوبارهٔ نتایج جست‌وجوی اسناد"),
        ("docs.embed", "نمایه‌سازی معنایی اسناد"),
        ("docs.summary", "خلاصهٔ اسناد"),
        ("reports.nl", "گزارش‌ساز زبان طبیعی"),
        ("reports.narrative", "روایت و پیشنهاد گزارش‌ها"),
        ("reports.insights", "پیشنهادهای بهبود از بینش‌ها"),
    ];
}
