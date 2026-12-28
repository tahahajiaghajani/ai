using System.Globalization;
using Raval.Core.Access;
using Raval.Core.Http;
using Raval.Core.Settings;

namespace Raval.Modules.Ai;

/// <summary>
/// Runtime settings of the AI platform (core.settings key "ai", edited by people with ManageAi): features,
/// scheduler limits, quotas, timeouts, the bundled runtime's launch options and the sensitive-data rule.
/// Prompt overrides live in ai.prompts (<see cref="AiPrompts"/>). Zero means "from the hardware profile".
/// </summary>
[SettingsSection("ai", Perm.ManageAi)]
public sealed class AiSettings : IValidatedSettings
{
    /// <summary>Checked when an administrator saves the section (stored values are filtered again at launch).</summary>
    public Dictionary<string, string[]> Validate() => LlamaServerArgs.Errors(ExtraArgs, "extraArgs");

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
    /// <summary>Calls waiting for one model (every provider's model — chat, large chat, embeddings, rerank — has its own
    /// queue); beyond it new calls for that model are refused with "busy".</summary>
    public int MaxQueue { get; set; } = 200;
    /// <summary>Calls one person asked for (Interactive, Standard) waiting in the queue.</summary>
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
    /// <summary>Tokens (in + out) one person may use per Tehran day; 0 = unlimited. Only what a person asks for counts
    /// (Interactive, Standard): system work — Background and Bulk calls such as their documents' embeddings and summaries
    /// or their cases' AI tasks — is not counted, though ai.usage keeps their id for reports.</summary>
    public long DailyTokenQuota { get; set; } = 300_000;

    // ---------------------------------------------------------------------------------------- timeouts (queue + answer)
    public int InteractiveTimeoutSeconds { get; set; } = 180;
    public int StandardTimeoutSeconds { get; set; } = 600;
    public int BackgroundTimeoutSeconds { get; set; } = 1800;
    public int BulkTimeoutSeconds { get; set; } = 3600;
    /// <summary>A model that sends nothing for this long is treated as failed (fallback to the next provider): before
    /// its first byte (providers other than the bundled runtime, which answers only after reading the prompt) and
    /// between the lines of an answer.</summary>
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
        ("process.compose.structure", "ساخت کامل فرایند: طراحی مراحل و مسئولان"),
        ("process.compose.forms", "ساخت کامل فرایند: طراحی فرم‌ها و فیلدها"),
        ("process.compose.repair", "ساخت کامل فرایند: اصلاح خودکار"),
        ("process.compose.review", "ساخت کامل فرایند: بازبینی نهایی"),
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
        ("query.rql", "تبدیل پرسش فارسی به جست‌وجوی پیشرفته (RQL)"),
    ];
}

/// <summary>
/// Extra llama-server arguments (settings <see cref="AiSettings.ExtraArgs"/>, a model's own args) are limited to an
/// allow-list of tuning options. The bundled runtime must stay on 127.0.0.1 behind its random API key and keep the
/// model, alias, context and slots Raval planned; options that bind other addresses, add keys, read, write or fetch
/// files or reach other hosts would run with the service account's rights (--host, --api-key, --path, --log-file,
/// -mu, -hf, --rpc, --chat-template-file …) and are refused on save and dropped at launch. So are options the bundled
/// build (packaging/deps.json) no longer knows, which would stop it at start for every role (--mlock and --no-mmap are
/// its -lm/--load-mode now; --defrag-thold and --attention are gone): the list is the build's, checked against its
/// --help. For the same reason an option that takes a value is never passed without one (llama-server would take the
/// next argument as its value, or stop), nor a load mode the build does not know.
/// </summary>
public static class LlamaServerArgs
{
    /// <summary>Allowed option → whether it takes a value (llama.cpp takes the next argument as the value).</summary>
    private static readonly Dictionary<string, bool> Allowed = Build(
        flags:
        [
            "--jinja", "--no-jinja", "-cb", "--cont-batching", "-nocb", "--no-cont-batching", "--metrics",
            "--slots", "--no-slots", "--no-webui", "--swa-full", "-kvu", "--kv-unified", "-nkvo", "--no-kv-offload", "-cmoe", "--cpu-moe",
            "--context-shift", "--no-context-shift", "--no-warmup", "--check-tensors", "--no-op-offload", "-sp", "--special", "--ignore-eos",
        ],
        withValue:
        [
            // memory, devices and threads
            "-ctk", "--cache-type-k", "-ctv", "--cache-type-v", "-b", "--batch-size", "-ub", "--ubatch-size", "-t", "--threads",
            "-tb", "--threads-batch", "-ngl", "--gpu-layers", "--n-gpu-layers", "-sm", "--split-mode", "-ts", "--tensor-split",
            "-mg", "--main-gpu", "-dev", "--device", "-ot", "--override-tensor", "-ncmoe", "--n-cpu-moe", "--numa", "--prio", "--poll",
            "-C", "--cpu-mask", "-Cr", "--cpu-range", "--cpu-strict", "-cram", "--cache-ram", "--cache-reuse", "-lm", "--load-mode",
            "-sps", "--slot-prompt-similarity", "--keep", "-to", "--timeout", "--threads-http",
            // sampling defaults
            "--temp", "--top-k", "--top-p", "--min-p", "--top-nsigma", "--typical", "--xtc-probability", "--xtc-threshold",
            "--repeat-last-n", "--repeat-penalty", "--presence-penalty", "--frequency-penalty", "--dry-multiplier", "--dry-base",
            "--dry-allowed-length", "--dry-penalty-last-n", "--dynatemp-range", "--dynatemp-exp", "--mirostat", "--mirostat-lr",
            "--mirostat-ent", "-s", "--seed", "--samplers", "--sampling-seq", "-n", "--n-predict", "--predict",
            // chat template and reasoning (templates inline or built in, never from a file)
            "--reasoning-format", "--reasoning-budget", "--chat-template", "--chat-template-kwargs",
            // rope and pooling
            "--rope-scaling", "--rope-scale", "--rope-freq-base", "--rope-freq-scale", "--yarn-orig-ctx", "--yarn-ext-factor",
            "--yarn-attn-factor", "--yarn-beta-slow", "--yarn-beta-fast", "--pooling",
        ]);

    /// <summary>Flash attention takes a value, in lower case (on|off|auto …): without one the bundled build reads the
    /// next argument as its value and stops. Saving one without a value is refused; one stored so (older builds took
    /// none, meaning on) is passed as «on».</summary>
    private static readonly HashSet<string> FlashAttention = new(["-fa", "--flash-attn"], StringComparer.Ordinal);
    private static readonly HashSet<string> FlashAttentionValues = new(["on", "off", "auto", "true", "false", "1", "0", "enabled", "disabled"], StringComparer.OrdinalIgnoreCase);

    /// <summary>How the model file is loaded (it replaced --mlock and --no-mmap): one of the bundled build's modes, in lower
    /// case — another value, a mode in capitals or none at all stops llama-server at start. A mode in capitals is passed in
    /// lower case; another value, or none, is refused on save and dropped at launch.</summary>
    private static readonly HashSet<string> LoadMode = new(["-lm", "--load-mode"], StringComparer.Ordinal);
    private static readonly string[] LoadModeValues = ["auto", "none", "mmap", "mlock", "mmap+mlock", "dio"];

    private static Dictionary<string, bool> Build(string[] flags, string[] withValue)
    {
        var d = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var f in flags) d[f] = false;
        foreach (var f in withValue) d[f] = true;
        return d;
    }

    /// <summary>llama.cpp reads "--a_b" as "--a-b".</summary>
    private static string Canonical(string arg) => arg.StartsWith("--", StringComparison.Ordinal) ? arg.Replace('_', '-') : arg;

    /// <summary>A value may not look like an option (a negative number may): what llama.cpp would read as an option
    /// is judged as one.</summary>
    private static bool IsValue(string arg) =>
        !arg.StartsWith('-') || double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    /// <summary>The arguments that may be passed and the ones that may not (a value is only ever passed right after the
    /// allowed option it belongs to; the value of a refused option is refused with it).</summary>
    public static (List<string> Allowed, List<string> Rejected) Split(IEnumerable<string?>? args)
    {
        var (options, rejected) = Options(args);
        return ([.. options.SelectMany(o => o.Value is null ? [o.Option] : new[] { o.Option, o.Value })], rejected);
    }

    /// <summary>What an argument is: an allowed option (with its value), one outside the allow-list (or a stray value), an
    /// option that takes a value given none, or one whose value the bundled build refuses.</summary>
    private enum Kind { Allowed, Refused, NoValue, BadValue }

    private sealed record Item(Kind Kind, string Option, string? Value);

    private static List<Item> Parse(IEnumerable<string?>? args)
    {
        var items = new List<Item>();
        var list = (args ?? []).Select(a => a?.Trim() ?? "").Where(a => a.Length > 0).ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var arg = list[i];
            var name = Canonical(arg);
            var next = i + 1 < list.Count ? list[i + 1] : null;
            if (FlashAttention.Contains(name))
            {
                items.Add(new(Kind.Allowed, arg, next is not null && FlashAttentionValues.Contains(next) ? list[++i].ToLowerInvariant() : "on"));
                continue;
            }
            if (!Allowed.TryGetValue(name, out var takesValue))
            {
                items.Add(new(Kind.Refused, arg, null));
                continue;
            }
            if (!takesValue)
            {
                items.Add(new(Kind.Allowed, arg, null));
                continue;
            }
            // llama-server takes the next argument as the value whatever it is, or stops when there is none: an option
            // without its value is never passed
            if (next is null || !IsValue(next))
            {
                items.Add(new(Kind.NoValue, arg, null));
                continue;
            }
            var value = list[++i];
            if (!LoadMode.Contains(name)) items.Add(new(Kind.Allowed, arg, value));
            else if (LoadModeValues.FirstOrDefault(m => string.Equals(m, value, StringComparison.OrdinalIgnoreCase)) is { } mode) items.Add(new(Kind.Allowed, arg, mode));
            else items.Add(new(Kind.BadValue, arg, value));
        }
        return items;
    }

    /// <summary>The allowed options with their values (as <see cref="Split"/> passes them, in order) and the refused
    /// arguments: those outside the allow-list, an option that takes a value given none, a load mode the bundled build
    /// does not know (with its value).</summary>
    public static (List<(string Option, string? Value)> Allowed, List<string> Rejected) Options(IEnumerable<string?>? args)
    {
        var items = Parse(args);
        return ([.. items.Where(x => x.Kind == Kind.Allowed).Select(x => (x.Option, x.Value))],
            [.. items.Where(x => x.Kind != Kind.Allowed).SelectMany(x => x.Value is null ? [x.Option] : new[] { x.Option, x.Value })]);
    }

    /// <summary>The name llama.cpp reads an option by ("--cache_ram" is "--cache-ram").</summary>
    public static string NameOf(string option) => Canonical(option.Trim());

    /// <summary>The spellings of one allowed option: its short and long names, and a switch with the one that turns it off.</summary>
    private static readonly string[][] Spellings =
    [
        ["--jinja", "--no-jinja"], ["-cb", "--cont-batching", "-nocb", "--no-cont-batching"], ["--slots", "--no-slots"], ["-kvu", "--kv-unified"],
        ["-nkvo", "--no-kv-offload"], ["-cmoe", "--cpu-moe"], ["--context-shift", "--no-context-shift"], ["-sp", "--special"], ["-fa", "--flash-attn"],
        ["-ctk", "--cache-type-k"], ["-ctv", "--cache-type-v"], ["-b", "--batch-size"], ["-ub", "--ubatch-size"], ["-t", "--threads"],
        ["-tb", "--threads-batch"], ["-ngl", "--gpu-layers", "--n-gpu-layers"], ["-sm", "--split-mode"], ["-ts", "--tensor-split"],
        ["-mg", "--main-gpu"], ["-dev", "--device"], ["-ot", "--override-tensor"], ["-ncmoe", "--n-cpu-moe"], ["-C", "--cpu-mask"],
        ["-Cr", "--cpu-range"], ["-lm", "--load-mode"], ["-cram", "--cache-ram"], ["-sps", "--slot-prompt-similarity"], ["-to", "--timeout"],
        ["-s", "--seed"], ["-n", "--n-predict", "--predict"],
    ];

    private static readonly Dictionary<string, string> OptionKeys =
        Spellings.SelectMany(g => g.Select(name => (name, key: g[0]))).ToDictionary(x => x.name, x => x.key, StringComparer.Ordinal);

    /// <summary>One key for every spelling of an option (<see cref="NameOf"/>, a short or a long name, a switch or the one
    /// that turns it off): "--flash_attn", "-fa" and "--flash-attn" are one option.</summary>
    public static string KeyOf(string option)
    {
        var name = NameOf(option);
        return OptionKeys.GetValueOrDefault(name, name);
    }

    /// <summary>
    /// Each option once, as llama-server reads a repeated one (the last value counts; repeating it is deprecated and
    /// warned about): of every option however spelt the last one is kept, where it stands. The two llama-server adds up
    /// are given once with all of their values: tensor overrides (<c>-ot</c>) as one list, the later ones first, so that
    /// where two name the same tensors the later wins as for any other option; the template's arguments
    /// (<c>--chat-template-kwargs</c>) as one object, a later key over an earlier.
    /// </summary>
    public static List<(string Option, string? Value)> Once(IReadOnlyList<(string Option, string? Value)> options)
    {
        var last = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < options.Count; i++) last[KeyOf(options[i].Option)] = i;
        var kept = new List<(string Option, string? Value)>();
        for (var i = 0; i < options.Count; i++)
        {
            var key = KeyOf(options[i].Option);
            if (last[key] != i) continue;
            var all = options.Where(o => KeyOf(o.Option) == key).Select(o => o.Value).OfType<string>().ToList();
            var value = options[i].Value;
            if (key == "-ot" && all.Count > 1) value = string.Join(",", Enumerable.Reverse(all));
            else if (key == "--chat-template-kwargs" && all.Count > 1 && Merged(all) is { } merged) value = merged;
            kept.Add((options[i].Option, value));
        }
        return kept;
    }

    private static string? Merged(List<string> objects)
    {
        var merged = new System.Text.Json.Nodes.JsonObject();
        foreach (var text in objects)
        {
            System.Text.Json.Nodes.JsonNode? node;
            try { node = System.Text.Json.Nodes.JsonNode.Parse(text); }
            catch (System.Text.Json.JsonException) { return null; }
            if (node is not System.Text.Json.Nodes.JsonObject o) return null;
            foreach (var (k, v) in o) merged[k] = v?.DeepClone();
        }
        return merged.ToJsonString();
    }

    /// <summary>Arguments outside the allow-list, an option that takes a value given none (flash attention too), and a
    /// load mode the bundled build does not know, as validation errors (field → Persian messages); empty when all go.</summary>
    public static Dictionary<string, string[]> Errors(IEnumerable<string?>? args, string field)
    {
        var list = (args ?? []).Select(a => a?.Trim() ?? "").Where(a => a.Length > 0).ToList();
        var items = Parse(list);
        var rejected = items.Where(x => x.Kind == Kind.Refused).Select(x => x.Option).ToList();
        var messages = new List<string>();
        if (rejected.Count > 0)
            messages.Add($"این آرگومان‌ها برای llama-server مجاز نیست: {string.Join(" ", rejected)} — نشانی، درگاه، کلید، مسیر مدل و گزینه‌هایی که فایل یا میزبان دیگری را به کار می‌گیرند را خود روال تعیین می‌کند، "
                + "و گزینه‌ای که llama.cpp همراه روال نمی‌شناسد آن را از کار می‌اندازد (به جای ‎--mlock‎ و ‎--no-mmap‎ گزینهٔ ‎-lm‎ با mlock، mmap+mlock یا none را به کار ببرید).");
        for (var i = 0; i < list.Count; i++)
            if (FlashAttention.Contains(Canonical(list[i])) && (i + 1 >= list.Count || !FlashAttentionValues.Contains(list[i + 1])))
            {
                messages.Add($"‎{list[i]}‎ مقدار می‌خواهد: on، off یا auto (مثلاً «‎{list[i]} on‎»).");
                break;
            }
        var modes = $"{string.Join("، ", LoadModeValues.SkipLast(1))} یا {LoadModeValues[^1]}";
        foreach (var x in items.Where(x => x.Kind is Kind.NoValue or Kind.BadValue))
            messages.Add(!LoadMode.Contains(Canonical(x.Option)) ? $"‎{x.Option}‎ مقدار می‌خواهد: llama-server بی مقدار آن آغاز نمی‌شود."
                : x.Value is null ? $"‎{x.Option}‎ مقدار می‌خواهد: یکی از {modes} (مثلاً «‎{x.Option} mlock‎»)."
                : $"llama.cpp همراه روال ‎{x.Option} {x.Value}‎ را نمی‌پذیرد: مقدار آن یکی از {modes} است (مثلاً «‎{x.Option} mlock‎»).");
        return messages.Count == 0 ? [] : new Dictionary<string, string[]> { [field] = [.. messages] };
    }

    /// <summary>Refuses arguments outside the allow-list (settings and model entries, on save).</summary>
    public static void Validate(IEnumerable<string?>? args, string field)
    {
        if (Errors(args, field) is { Count: > 0 } errors) throw ApiException.Validation(errors);
    }
}
