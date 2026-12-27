using System.Text.Json.Nodes;
using Raval.Core.Ai;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Composer.Compile;

// §3.1 forms: the case form and step forms, fields canonicalised against the catalog, existing forms reused as is.
internal sealed partial class CompileRun
{
    /// <summary>What a known field's definition may carry into another form: what describes the value itself. Rules over
    /// other fields (visibleIf, calc, uniqueWith, defaultExpr, a lookup's fill …) name fields of the form it came from.</summary>
    private static readonly string[] PortableProperties =
        ["options", "validation", "sensitive", "mask", "showWords", "decimals", "accept", "maxSizeMb", "multiple", "placeholder", "help"];

    /// <summary>Types that mean nothing outside their own form (computed from it, or layout).</summary>
    private static readonly HashSet<string> NotPortable = ["calc", "autonumber", "hidden", "grid", "html", "divider"];

    /// <summary>Kinds of values specific enough that «کد ملی متقاضی» is the organisation's «کد ملی».</summary>
    private static readonly HashSet<string> SpecificFamilies =
        ["nationalCode", "legalId", "sheba", "card", "mobile", "phone", "email", "postalCode", "orgUnit", "user", "group", "image", "file"];

    private readonly HashSet<KnownField> _nearUsed = [];
    private readonly List<(FieldInfo Field, string State)> _startStates = [];

    private void BuildForms(string processName)
    {
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string UniqueRef(string? wanted, string fallback)
        {
            var r = PersianText.Clean(wanted);
            if (r.Length == 0) r = fallback;
            var candidate = r;
            for (var i = 2; !refs.Add(candidate); i++) candidate = r + i;
            return candidate;
        }

        var planForms = Apart((plan.Forms ?? []).Where(f => f is not null).ToList());
        var caseForms = planForms.Where(f => !IsStepRole(f)).ToList();
        var primary = caseForms.FirstOrDefault();
        _case = new FormInfo
        {
            Plan = primary, Ref = UniqueRef(primary?.Ref, "case"), Role = FormRoles.Case,
            Title = PersianText.Clean(primary?.Title) is { Length: > 0 } t ? t : processName,
        };
        _forms.Add(_case);
        var section = 0;
        void Gather(FormInfo form, PlanForm source)
        {
            foreach (var s in source.Sections ?? [])
            {
                section++;
                foreach (var f in s?.Fields ?? [])
                    if (f is not null) form.PlanFields.Add((section, PersianText.Clean(s!.Title), f));
            }
        }
        if (primary is not null) Gather(_case, primary);
        foreach (var extra in caseForms.Skip(1))
        {
            Warning($"روال یک فرم پرونده دارد؛ اطلاعات «{PersianText.Clean(extra.Title)}» به فرم پرونده افزوده شد.", _case.Ref);
            Gather(_case, extra);
        }

        foreach (var pf in planForms.Where(IsStepRole))
        {
            var form = new FormInfo
            {
                Plan = pf, Ref = UniqueRef(pf.Ref, "f" + (_forms.Count + 1)), Role = FormRoles.Step,
                Title = PersianText.Clean(pf.Title) is { Length: > 0 } t2 ? t2 : "فرم مرحله",
            };
            var owner = StepById(pf.Step);
            foreach (var s in _all)
            {
                var names = owner == s || string.Equals((s.Plan.Form ?? "").Trim(), (pf.Ref ?? "").Trim(), StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pf.Ref);
                if (!names) continue;
                if (!s.Person)
                {
                    Warning($"فرم «{form.Title}» برای «{s.Name}» آمده که کسی انجامش نمی‌دهد؛ به آن وصل نشد.", form.Ref);
                    continue;
                }
                if (s.StepForm is not null)
                {
                    Warning($"«{s.Name}» یک فرم مرحله دارد («{s.StepForm.Title}»)؛ «{form.Title}» به آن وصل نشد.", s.Id);
                    continue;
                }
                s.StepForm = form;
                form.Steps.Add(s);
            }
            if (form.Steps.Count == 0)
            {
                Warning($"فرم «{form.Title}» به هیچ مرحله‌ای وصل نیست و ساخته نمی‌شود.", form.Ref);
                continue;
            }
            Gather(form, pf);
            _forms.Add(form);
        }
        foreach (var s in _all)
        {
            var wanted = (s.Plan.Form ?? "").Trim();
            if (wanted.Length == 0 || s.StepForm is not null || string.Equals(wanted, _case.Ref, StringComparison.OrdinalIgnoreCase)
                || string.Equals(wanted, (primary?.Ref ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (planForms.Any(f => string.Equals((f.Ref ?? "").Trim(), wanted, StringComparison.OrdinalIgnoreCase))) continue;
            Warning($"«{s.Name}» فرم «{wanted}» را می‌خواهد که در روال نیست؛ فرم پرونده را نشان می‌دهد.", s.Id);
        }

        // existing forms first: their keys cannot change, so new fields are keyed around them
        if (!_alone) foreach (var form in _forms) DecideExisting(form);
        foreach (var form in _forms.Where(f => !f.IsNew))
            foreach (var f in form.Fields)
                if (!_keys.Add(f.Key) || f.Key.StartsWith("decision_", StringComparison.Ordinal))
                    Error("key_collision", $"«{f.Label}» در فرم «{form.Title}» کلید «{f.Key}» را دارد که در این روال نام اطلاعات دیگری یا متغیری از موتور فرایند است؛ یکی جای دیگری را در متغیرهای پرونده می‌گیرد. به جای این فرم، فرم تازه‌ای بخواهید.", form.Ref);
        foreach (var form in _forms.Where(f => f.IsNew)) BuildNew(form);

        AttachFields();
        EnteredSooner();
        Formulas();
        Checks();
        Dependents();
        AssignFormKeys();
        foreach (var form in _forms.Where(f => f.IsNew)) FinishSchema(form);
    }

    /// <summary>The question whether the forms the text names are sections of the case form or forms of their own.</summary>
    internal const string FormsQuestion = "forms", AsSections = "sections", AsForms = "apart";

    /// <summary>
    /// «کارشناس خرید فرم استعلام قیمت را پر می‌کند»: a form the text names for a step (<see cref="PlanSection.Form"/>) is a section of the case form, which the steps after it see;
    /// where the person wants each to be a form of its own, it is one, filled in at its step alone. The plan itself stays as it is.
    /// </summary>
    private List<PlanForm> Apart(List<PlanForm> forms)
    {
        if (_alone || forms.FirstOrDefault(f => !IsStepRole(f)) is not { } main || !string.IsNullOrWhiteSpace(main.Existing)) return forms;
        var steps = _all.Where(s => s.Person).ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        string? Of(PlanSection s) => !string.IsNullOrWhiteSpace(s.Form) && s.Fields.Count > 0 && s.Fields.Select(f => f.Step).Distinct().ToList() is [{ Length: > 0 } one] && one != "start" && steps.ContainsKey(one) ? one : null;
        var named = (main.Sections ?? []).Where(s => s is not null && Of(s) is not null).ToList();
        // (a step has one form; what several steps fill in together stays where all of them see it)
        named = [.. named.Where(s => named.Count(x => Of(x) == Of(s)) == 1 && forms.All(f => !IsStepRole(f) || !string.Equals(f.Step, Of(s), StringComparison.OrdinalIgnoreCase)))];
        if (named.Count == 0) return forms;
        var titles = named.Select(s => PersianText.Clean(s.Form)).ToList();
        var answer = Ask(new ComposerQuestion
        {
            Id = FormsQuestion, Kind = "form", Required = false,
            Text = named.Count == 1 ? $"شرح برای یک مرحله فرم «{titles[0]}» را نام برده است. بخشی از فرم پرونده باشد یا فرمی جدا؟" : $"شرح برای مرحله‌ها این فرم‌ها را نام برده است: {CompileText.Quoted(titles)}. بخش‌های یک فرم پرونده باشند یا فرم‌هایی جدا؟",
            Options =
            [
                new QuestionOption(AsSections, named.Count == 1 ? "بخشی از فرم پرونده" : "بخش‌های یک فرم پرونده", "هر بخش فقط در مرحلهٔ خودش پر می‌شود و مرحله‌های بعد آن را می‌بینند. اکنون چنین است."),
                new QuestionOption(AsForms, named.Count == 1 ? "فرم جدا" : "هر کدام یک فرم جدا", "فرم با همین نام ساخته می‌شود و فقط در مرحلهٔ خودش باز می‌شود؛ مرحله‌های بعد آن را در پرونده نمی‌بینند."),
            ],
            Answer = Answer(FormsQuestion, [AsSections, AsForms]),
        });
        if (answer != AsForms) return forms;
        var start = main.Sections!.FirstOrDefault(s => s is not null && !string.IsNullOrWhiteSpace(s.Form) && s.Fields.All(f => f.Step is null or "start"))?.Form;
        var rest = new PlanForm
        {
            Ref = main.Ref, Role = main.Role, Step = main.Step, Existing = main.Existing, Sections = [.. main.Sections!.Where(s => !named.Contains(s))],
            // (what is left of it is the first form)
            Title = start is null ? main.Title : "فرم " + PersianText.Clean(start),
        };
        return [.. forms.Select(f => f == main ? rest : f), .. named.Select(s => new PlanForm { Ref = "form_" + Of(s), Title = "فرم " + PersianText.Clean(s.Form), Role = FormRoles.Step, Step = Of(s), Sections = [new PlanSection { Title = s.Title, Fields = s.Fields }] })];
    }

    private static bool IsStepRole(PlanForm f) => string.Equals((f.Role ?? "").Trim(), FormRoles.Step, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------------------------------ one form alone
    /// <summary>The form of a plan without steps is asked for by itself: it is made new, whatever forms there are.</summary>
    private bool _alone;

    /// <summary>The plan's form alone (the form agent, §9): made new, as the person asked, with the organisation's fields and lists; its
    /// forms like this one are named so that none is made twice.</summary>
    public DraftedForm FormAlone()
    {
        _alone = true;
        _processKey = "form";
        BuildForms(PersianText.Clean(plan.Name) is { Length: > 0 } name ? name : "فرم جدید");
        return new DraftedForm(_case.Title, _case.Schema!, [.. _case.Fields.Where(f => f.ReusedFromKey is not null).Select(f => f.Label)], Alike(_case), [.. _issues.Select(i => i.Message).Distinct()]);
    }

    /// <summary>Most forms named as like this one.</summary>
    private const int MaxAlike = 3;

    /// <summary>The published forms like this one: near its title, or with half of its fields (three at least) by the same names.</summary>
    private List<SimilarForm> Alike(FormInfo form)
    {
        var labels = form.PlanFields.Select(p => ComposerText.Norm(p.Field.Label)).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. catalog.Forms.Where(f => f.Kind == "form" && f.Fields.Count > 0)
                .Select(f => (Form: f, Shared: f.Fields.Count(x => labels.Contains(ComposerText.Norm(x.Label))), Near: NearTitle(form.Title, f.Title)))
                .Where(x => x.Near || x.Shared >= 3 && x.Shared * 2 >= labels.Count)
                .OrderByDescending(x => x.Near).ThenByDescending(x => x.Shared).ThenBy(x => x.Form.Title, StringComparer.Ordinal).ThenBy(x => x.Form.Key, StringComparer.Ordinal)
                .Take(MaxAlike).Select(x => new SimilarForm(x.Form.Id, x.Form.Key, x.Form.Title, x.Shared)),
        ];
    }

    /// <summary>A title that holds the other's words (without «فرم»), or is near it.</summary>
    private static bool NearTitle(string? one, string? other)
    {
        static string Bare(string? t) => string.Join(' ', ComposerText.Words(t).Where(w => w != ComposerText.Norm("فرم")));
        return Bare(one) is { Length: > 0 } a && Bare(other) is { Length: > 0 } b
            && (ComposerText.ContainsWords(a, b) || ComposerText.ContainsWords(b, a) || ComposerText.Similarity(a, b) >= 0.7);
    }

    // ------------------------------------------------------------------------------------------ existing forms
    /// <summary>A form the plan proposes to reuse (<see cref="PlanForm.Existing"/>): as is when it holds every field the
    /// plan describes; otherwise the person chooses (form:&lt;ref&gt;) between it without the missing fields and a new
    /// form copied from it — until they do, the composition keeps everything they described (a new copy).</summary>
    private void DecideExisting(FormInfo form)
    {
        var wanted = PersianText.Clean(form.Plan?.Existing);
        if (wanted.Length == 0)
        {
            // the agent did not say so, but a published form is this one: its title and most of its fields
            if (Lookalike(form) is not { } like) return;
            Info($"فرم موجود «{like.Title}» با همین عنوان و بیشتر همین اطلاعات پیدا شد و به جای فرم تازه به کار می‌رود.", form.Ref);
            wanted = like.Key;
        }
        var existing = catalog.Forms.FirstOrDefault(f => string.Equals(f.Key, wanted, StringComparison.OrdinalIgnoreCase))
            ?? (catalog.Forms.Where(f => ComposerText.Norm(f.Title) == ComposerText.Norm(wanted)).ToList() is [var one] ? one : null);
        if (existing is null)
        {
            Warning($"فرم «{wanted}» در فرم‌های منتشرشده‌ای که می‌بینید نیست؛ «{form.Title}» تازه ساخته می‌شود.", form.Ref);
            return;
        }
        var (mapped, missing) = MapOnto(existing, form);
        var qid = "form:" + form.Ref;
        var reuse = "reuse:" + existing.Key;
        // «گواهی پزشک» only for sick leave, of a form that asks it of everybody: a form in use is not changed for it
        var only = mapped.Where(m => !string.IsNullOrWhiteSpace(m.Plan.When) && !OwnCondition(m.Field)).ToList();
        if (only.Where(m => m.Field.Required).Select(m => m.Field.Label).ToList() is { Count: > 0 } always)
        {
            Info($"فرم «{existing.Title}» {CompileText.Quoted(always)} را از همه لازم دارد و شرح آن را فقط در یک حالت می‌خواهد؛ فرم تازه‌ای از روی آن ساخته می‌شود.", form.Ref);
            form.CopyOf = existing;
            return;
        }
        if (missing.Count == 0)
        {
            if (only.Count > 0 && Ask(new ComposerQuestion
                {
                    Id = qid, Kind = "form", About = form.Ref, Required = false,
                    Text = $"فرم «{existing.Title}» {CompileText.Quoted(only.Select(m => m.Field.Label))} را از همه می‌پرسد و شرح آن را فقط در یک حالت می‌خواهد. همان فرم به کار رود یا فرم تازه‌ای از روی آن با این شرط ساخته شود؟",
                    Options =
                    [
                        new QuestionOption(reuse, $"همان «{existing.Title}»", "فرم موجود دست نمی‌خورد؛ این اطلاعات همیشه پرسیده می‌شود و اختیاری است. اکنون چنین است."),
                        new QuestionOption("new", "فرم تازه با این شرط", $"فیلدهای «{existing.Title}» کپی می‌شوند و این اطلاعات فقط در همان حالت پرسیده می‌شود."),
                    ],
                    Answer = Answer(qid, [reuse, "new"]),
                }) == "new") form.CopyOf = existing;
            else Reuse(form, existing, mapped);
            return;
        }
        var labels = missing.Select(m => PersianText.Clean(m.Label)).ToList();
        // what a condition compares, or whose manager a step is for, cannot be left out: the process would not run without it
        var needed = labels.Where(l => Decides(l)).ToList();
        if (needed.Count > 0)
        {
            Info($"فرم «{existing.Title}» {CompileText.Quoted(needed)} را ندارد و شرط‌ها یا انجام‌دهندگان به آن وابسته‌اند؛ فرم تازه‌ای از روی آن ساخته می‌شود.", form.Ref);
            form.CopyOf = existing;
            return;
        }
        var answer = Ask(new ComposerQuestion
        {
            Id = qid, Kind = "form", About = form.Ref,
            Text = $"فرم «{existing.Title}» این اطلاعات را ندارد: {CompileText.Quoted(labels)}. همان فرم بدون آن‌ها به کار رود یا فرم تازه‌ای از روی آن ساخته شود؟",
            Options =
            [
                new QuestionOption(reuse, $"همان «{existing.Title}» بدون این اطلاعات", "فرم موجود دست نمی‌خورد؛ مرحله‌هایی که این اطلاعات را داشتند بی آن‌ها کار می‌کنند."),
                new QuestionOption("new", "فرم تازه با همهٔ اطلاعات", $"فیلدهای «{existing.Title}» کپی می‌شوند و اطلاعات تازه به آن افزوده می‌شود."),
            ],
            Answer = Answer(qid, [reuse, "new"]),
        });
        if (answer == reuse)
        {
            Reuse(form, existing, mapped);
            form.Dropped.AddRange(labels);
            Info($"فرم «{existing.Title}» بدون {CompileText.Quoted(labels)} به کار می‌رود.", form.Ref);
        }
        else form.CopyOf = existing;
    }

    /// <summary>Whether a condition of the plan compares this information, or who does a step is found by it.</summary>
    private bool Decides(string label)
    {
        var n = ComposerText.Norm(label);
        var steps = Pipeline.PlanParser.Flatten(plan.Steps).ToList();
        return Reading.TextEvidence.Compared(steps).Any(f => ComposerText.Norm(f) == n)
            || steps.SelectMany(x => x.Everybody()).SelectMany(a => (a.Or ?? []).Append(a)).Any(a => a.Of is not null && ComposerText.Norm(a.Of) == n);
    }

    /// <summary>The one published form (not a list) the plan's case form looks like: a title that holds the other's words
    /// (without «فرم») or is near it, and at least half of that form's fields (two at least) among the plan's.</summary>
    private CatalogForm? Lookalike(FormInfo form)
    {
        if (form.Role != FormRoles.Case || form.Plan is null || ComposerText.Words(form.Title).All(w => w == ComposerText.Norm("فرم"))) return null;
        // a near title and half its fields, or every one of its fields (three at least) whatever the title
        var hits = catalog.Forms.Where(f => f.Kind == "form" && f.Fields.Count > 0)
            .Where(f => MapOnto(f, form).Mapped.Count is var n && ((n >= 2 && n * 2 >= f.Fields.Count && NearTitle(form.Title, f.Title)) || (n >= 3 && n == f.Fields.Count)))
            .ToList();
        return hits is [var one] ? one : null;
    }

    /// <summary>The plan's fields of a form matched to an existing form's fields by canonical label (each existing field
    /// once), and those it does not have.</summary>
    private (List<(PlanField Plan, CatalogField Field)> Mapped, List<PlanField> Missing) MapOnto(CatalogForm existing, FormInfo form)
    {
        var free = existing.Fields.ToList();
        var mapped = new List<(PlanField, CatalogField)>();
        var missing = new List<PlanField>();
        foreach (var (_, _, pf) in form.PlanFields)
        {
            var names = new[] { pf.Existing, pf.Label }.Select(PersianText.Clean).Where(n => n.Length > 0).Distinct().ToList();
            if (names.Count == 0) continue; // a field without a name is reported when the form is built
            // («مبلغ» in dollars is not the form's «مبلغ» in rials)
            var fits = free.Where(cf => cf.Type != "currency" || !FormAi.InOtherMoney(names[^1], pf.Help)).ToList();
            var hit = fits.FirstOrDefault(cf => names.Any(n => ComposerText.Norm(n) == ComposerText.Norm(cf.Label) || string.Equals(n, cf.Key, StringComparison.Ordinal)));
            if (hit is null)
            {
                var family = Family(EffectiveType(names[^1], pf.Type));
                hit = fits.Where(cf => Family(cf.Type) == family)
                    .Select(cf => (cf, score: names.Max(n => ComposerText.Similarity(n, cf.Label))))
                    .Where(x => x.score >= 0.75)
                    .OrderByDescending(x => x.score)
                    .Select(x => x.cf)
                    .FirstOrDefault();
            }
            if (hit is null) missing.Add(pf);
            else
            {
                mapped.Add((pf, hit));
                free.Remove(hit);
            }
        }
        return (mapped, missing);
    }

    /// <summary>The form says itself when the field is shown or required.</summary>
    private static bool OwnCondition(CatalogField f) => f.Conditional || f.Definition["visibleIf"] is not null || f.Definition["requiredIf"] is not null;

    /// <summary>It is shown to nobody else than those it is asked of: required of them, it is missed by nobody else.</summary>
    private static bool HidesItself(CatalogField f) => f.Definition["visibleIf"] is not null || f.Conditional && f.Definition["requiredIf"] is null;

    private void Reuse(FormInfo form, CatalogForm existing, List<(PlanField Plan, CatalogField Field)> mapped)
    {
        form.Existing = existing;
        form.Key = existing.Key;
        form.Title = existing.Title;
        foreach (var cf in existing.Fields)
        {
            var pf = mapped.FirstOrDefault(m => m.Field == cf).Plan;
            var f = new FieldInfo
            {
                Form = form, Plan = pf, Key = cf.Key, Label = cf.Label, Type = cf.Type,
                // (what is asked only in one case is required of nobody else: this form cannot tell them apart, unless it does so itself)
                Required = cf.Required || pf?.Required == true && (string.IsNullOrWhiteSpace(pf.When) || HidesItself(cf)),
                Sensitive = cf.Sensitive, Options = OptionsOf(cf.Definition["options"]), ReusedFromForm = existing.Title, ReusedFromKey = cf.Key,
                Conditional = OwnCondition(cf),
            };
            Alias(f, cf.Label, pf?.Label, pf?.Existing);
            form.Fields.Add(f);
        }
    }

    // ------------------------------------------------------------------------------------------ new forms
    private void BuildNew(FormInfo form)
    {
        var copied = new List<FieldInfo>();
        var rest = form.PlanFields.ToList();
        if (form.CopyOf is { } source)
        {
            var (mapped, _) = MapOnto(source, form);
            foreach (var cf in source.Fields)
            {
                var pf = mapped.FirstOrDefault(m => m.Field == cf).Plan;
                if (pf is not null) rest.RemoveAll(x => x.Field == pf);
                // (what the plan has of that name and is not it stands in its place)
                else if (rest.Any(x => ComposerText.Norm(x.Field.Label) == ComposerText.Norm(cf.Label))) continue;
                if (Portable(cf.Definition, cf.Type) is not { } def)
                {
                    Warning($"«{cf.Label}» از فرم «{source.Title}» ({TypeLabel(cf.Type)}) کپی نشد: بیرون از فرم خودش معنا ندارد.", form.Ref);
                    continue;
                }
                var f = NewField(form, pf, Keyed(def, UniqueKey(cf.Key), cf.Label, PersianText.Clean(pf?.Help)), cf.Label);
                f.Required = cf.Required || pf?.Required == true;
                f.ReusedFromForm = source.Title;
                f.ReusedFromKey = cf.Key;
                Alias(f, pf?.Label, pf?.Existing);
                copied.Add(f);
            }
            if (copied.Count > 0) form.Sections.Add((source.Title, copied));
        }
        foreach (var group in rest.GroupBy(x => x.Section))
        {
            var fields = new List<FieldInfo>();
            foreach (var (_, _, pf) in group)
                if (BuildField(form, pf) is { } f) fields.Add(f);
            if (fields.Count > 0) form.Sections.Add((group.First().Title is { Length: > 0 } t ? t : "اطلاعات", fields));
        }
        foreach (var (_, fields) in form.Sections) form.Fields.AddRange(fields);
        foreach (var dup in form.Fields.GroupBy(f => ComposerText.Norm(f.Label)).Where(g => g.Count() > 1))
            Error("duplicate_field", $"فرم «{form.Title}» «{dup.First().Label}» را {CompileText.Digits(dup.Count())} بار دارد؛ هر اطلاعات یک بار می‌آید.", form.Ref);
    }

    /// <summary>One field of a new form: a list reference, a known field of the organisation, or built as the form
    /// designer's AI builds fields (type and sensitivity from the label, key from the label).</summary>
    private FieldInfo? BuildField(FormInfo form, PlanField pf)
    {
        var label = PersianText.Clean(pf.Label);
        if (label.Length == 0)
        {
            Error("bad_field", $"فرم «{form.Title}»: یکی از اطلاعات نام ندارد.", form.Ref);
            return null;
        }
        var type = (pf.Type ?? "").Trim();
        if (type.Length == 0) type = "text";
        var options = (pf.Options ?? []).Select(PersianText.Clean).Where(o => o.Length > 0).Distinct().ToList();
        var help = PersianText.Clean(pf.Help);
        if (type == "grid" || pf.Columns.Count > 0) return BuildTable(form, pf, label, help);
        if (type == "lookup" || !string.IsNullOrWhiteSpace(pf.Lookup)) return BuildLookup(form, pf, label, options, help);
        if (!FormAi.GenTypes.Contains(type))
        {
            Warning($"نوع «{type}» برای «{label}» شناخته نیست؛ متن کوتاه گذاشته شد.", form.Ref);
            type = "text";
        }
        // a text the conditions read as yes/no, or compare as a number: of the type they need
        if (type is "text" or "textarea" && ConditionUse(label) is { } needed)
        {
            Info($"«{label}» در شرط‌ها {(needed == "checkbox" ? "بله/خیر" : "عدد")} سنجیده می‌شود؛ نوع آن {(needed == "checkbox" ? "گزینهٔ بله/خیر" : "عدد")} شد.", form.Ref);
            type = needed;
        }
        // (a formula is made of this form's own information)
        if (string.IsNullOrWhiteSpace(pf.Formula) && Canonical(label, pf.Existing, EffectiveType(label, type), FormAi.InOtherMoney(label, help), options.Count > 1 || Weighed(label)) is { } known && Portable(known.Definition, known.Type) is { } def)
        {
            // as sensitive as any form that has it, or as its name says («کد ملی»): a copy never loosens the mark
            if (known.Sensitive || FormAi.Suggest(label).Sensitive)
            {
                def["sensitive"] = true;
                if (def["mask"] is null) def["mask"] = "last4";
            }
            Settings(def, pf, label, form);
            var f = NewField(form, pf, Keyed(def, UniqueKey(known.Key), label, help), label);
            f.ReusedFromForm = known.Forms.FirstOrDefault() ?? "";
            f.ReusedFromKey = known.Key;
            return f;
        }
        // («مدت قرارداد» compared with «شش ماه»: whoever enters it is told what it is counted in)
        if (help.Length == 0 && type is "number" or "integer" && !(ComposerText.Words(label) is ["تعداد" or "میزان" or "مدت", var of, ..] && TimeMeasure.Of(of) is not null) && TimeUnit(label, null, []) is { } unit) help = "به " + unit;
        var built = FormAi.Field(label, type, pf.Key, false, options, help.Length > 0 ? help : null, _keys);
        DistinctOptionValues(built);
        Settings(built, pf, label, form);
        return NewField(form, pf, built, label);
    }

    /// <summary>
    /// A table (the form's «grid»): each of its columns is made as a field of the form is — of the organisation's own where it has one —, keyed apart from the form's
    /// fields, so that a row's formula reads its own row. What is worked out of a row is read-only, and the columns of money are added up under the table.
    /// </summary>
    private FieldInfo? BuildTable(FormInfo form, PlanField pf, string label, string help)
    {
        var made = new List<(PlanField Plan, JsonObject Def, TableColumn Column)>();
        var keys = new HashSet<string>(_keys, StringComparer.Ordinal);
        foreach (var c in pf.Columns)
        {
            var name = PersianText.Clean(c.Label);
            if (name.Length == 0 || made.Any(m => ComposerText.Norm(m.Column.Label) == ComposerText.Norm(name))) continue;
            var type = (c.Type ?? "").Trim() is { Length: > 0 } t && FormAi.GenTypes.Contains(t) ? t : "text";
            var options = (c.Options ?? []).Select(PersianText.Clean).Where(o => o.Length > 0).Distinct().ToList();
            var hint = PersianText.Clean(c.Help);
            JsonObject def;
            if (string.IsNullOrWhiteSpace(c.Formula) && catalog.Fields.FirstOrDefault(k => ComposerText.Norm(k.Label) == ComposerText.Norm(name) && k.Type is not "lookup" && (k.Type != "currency" || !FormAi.InOtherMoney(name, hint))) is { } known && Portable(known.Definition, known.Type) is { } own)
            {
                if (known.Sensitive || FormAi.Suggest(name).Sensitive) { own["sensitive"] = true; own["mask"] ??= "last4"; }
                var key = known.Key;
                for (var i = 2; !keys.Add(key); i++) key = known.Key + i;
                def = Keyed(own, key, name, hint);
                if (c.Required) def["required"] = true;
            }
            else def = FormAi.Field(name, type, c.Key, c.Required, options, hint.Length > 0 ? hint : null, keys);
            DistinctOptionValues(def);
            Settings(def, c, name, form);
            made.Add((c, def, new TableColumn(name, J.Str(def, "key")!, J.Str(def, "type")!, J.Bool(def, "sensitive"))));
        }
        if (made.Count == 0)
        {
            Warning($"ستون‌های جدول «{label}» گفته نشده است؛ متن بلند گذاشته شد.", form.Ref);
            return NewField(form, pf, FormAi.Field(label, "textarea", pf.Key, false, [], help.Length > 0 ? help : null, _keys), label);
        }
        foreach (var (c, def, column) in made.Where(m => !string.IsNullOrWhiteSpace(m.Plan.Formula)).ToList()) RowFormula(form, label, c, def, column, made.Select(m => m.Column).ToList());
        var table = new JsonObject
        {
            ["type"] = "grid", ["key"] = UniqueKey(pf.Key is { } k0 && FormLinter.KeyRe().IsMatch(k0) && !ExprRunner.Reserved.Contains(k0) ? k0 : FormAi.KeyFrom(label)), ["label"] = label,
            ["components"] = new JsonArray([.. made.Select(m => (JsonNode)m.Def)]),
        };
        if (help.Length > 0) table["help"] = help;
        if (pf.Required) table["minRows"] = 1;
        if (made.Where(m => m.Column.Type == "currency" && !UnitPrice(m.Column.Label)).Select(m => (JsonNode)m.Column.Key).ToList() is { Count: > 0 } totals) table["totals"] = new JsonArray([.. totals]);
        var f = NewField(form, pf, table, label);
        f.Sensitive = made.Any(m => m.Column.Sensitive);
        f.Columns.AddRange(made.Select(m => m.Column));
        return f;
    }

    /// <summary>The price of one: nobody adds those up.</summary>
    private static bool UnitPrice(string label) => ComposerText.Words(label).Any(w => w is "واحد" or "فی" or "نرخ");

    /// <summary>What a column of a row is worked out from: the other columns of that row («مبلغ ردیف» = «تعداد» × «قیمت واحد»).</summary>
    private void RowFormula(FormInfo form, string table, PlanField c, JsonObject def, TableColumn column, List<TableColumn> columns)
    {
        var said = c.Formula!.TrimEnd();
        var js = new System.Text.StringBuilder();
        string? wrong = null;
        for (var at = 0; at < said.Length && wrong is null;)
        {
            var m = FormulaPart().Match(said, at);
            if (!m.Success || m.Length == 0) { wrong = "فرمولش خوانا نیست"; break; }
            at = m.Index + m.Length;
            if (!m.Groups["l"].Success) { js.Append(m.Groups["o"].Success ? $" {m.Groups["o"].Value} " : m.Groups["n"].Value); continue; }
            var name = ComposerText.Norm(m.Groups["l"].Value);
            if (columns.FirstOrDefault(x => x != column && ComposerText.Norm(x.Label) == name) is not { } of) wrong = $"«{PersianText.Clean(m.Groups["l"].Value)}» ستون آن نیست";
            else if (!FieldTypes.Numeric.Contains(of.Type)) wrong = $"«{of.Label}» عدد نیست";
            else js.Append(of.Type == "percent" ? $"(coalesce({of.Key}, 0) / 100)" : $"coalesce({of.Key}, 0)");
        }
        if (wrong is null && expressions.SyntaxError(js.ToString()) is { } error) wrong = error.TrimEnd('.');
        if (wrong is not null)
        {
            Warning($"ستون «{column.Label}» جدول «{table}» محاسباتی نشد و باید وارد شود: {wrong}.", form.Ref);
            return;
        }
        def.Remove("required");
        def.Remove("validation");
        def["calc"] = js.ToString();
        def["readOnlyIf"] = "true";
        def["help"] ??= "خودکار حساب می‌شود: " + Shown(said);
    }

    /// <summary>A reference to a list: only when the plan names one list the person may browse. Otherwise a drop-down
    /// with the plan's own options (several lists by that name: the person may pick one, lookup:&lt;label&gt;).</summary>
    private FieldInfo BuildLookup(FormInfo form, PlanField pf, string label, List<string> options, string help)
    {
        var target = PersianText.Clean(pf.Lookup);
        var lists = target.Length == 0 ? [] : catalog.Forms
            .Where(f => f.Kind == "list" && (string.Equals(f.Key, target, StringComparison.OrdinalIgnoreCase) || ComposerText.Norm(f.Title) == ComposerText.Norm(target)))
            .ToList();
        if (lists.Count == 0 && target.Length > 0)
            lists = catalog.Forms.Where(f => f.Kind == "list" && (ComposerText.ContainsWords(f.Title, target) || ComposerText.ContainsWords(target, f.Title))).ToList();
        lists = lists.DistinctBy(f => f.Key).ToList();
        var chosen = lists.Count == 1 ? lists[0] : null;
        if (lists.Count > 1)
        {
            var qid = "lookup:" + ComposerText.Norm(label);
            var answer = Ask(new ComposerQuestion
            {
                Id = qid, Kind = "field", About = form.Ref, Required = false,
                Text = $"«{label}» از کدام فهرست انتخاب شود؟",
                Options = [.. lists.Select(l => new QuestionOption(l.Key, l.Title, l.Key)), new QuestionOption("select", "فهرست کشویی با گزینه‌های خود فرم")],
                Answer = Answer(qid, lists.Select(l => l.Key).Append("select")),
            });
            chosen = lists.FirstOrDefault(l => l.Key == answer);
            if (answer is null) Info($"چند فهرست به نام «{target}» هست؛ تا یکی را برنگزینید «{label}» فهرست کشویی می‌ماند.", form.Ref);
        }
        if (chosen is not null)
        {
            var known = catalog.Fields.FirstOrDefault(k => ComposerText.Norm(k.Label) == ComposerText.Norm(label) && k.Type == "lookup"
                && (k.Definition["optionsSource"] as JsonObject)?["formKey"]?.GetValue<string>() == chosen.Key);
            var def = known is not null && Portable(known.Definition, "lookup") is { } kd ? kd : new JsonObject
            {
                ["type"] = "lookup",
                ["optionsSource"] = new JsonObject { ["formKey"] = chosen.Key, ["valueField"] = "$number", ["labelField"] = "$title" },
            };
            var f = NewField(form, pf, Keyed(def, UniqueKey(known?.Key ?? FormAi.KeyFrom(label)), label, help), label);
            if (known is not null)
            {
                f.ReusedFromForm = known.Forms.FirstOrDefault() ?? "";
                f.ReusedFromKey = known.Key;
            }
            return f;
        }
        if (lists.Count == 0)
            Info(target.Length == 0
                ? $"برای «{label}» فهرستی گفته نشده بود؛ فهرست کشویی با گزینه‌های خودش شد."
                : $"فهرستی به نام «{target}» پیدا نشد؛ «{label}» فهرست کشویی با گزینه‌های خودش شد.", form.Ref);
        var built = FormAi.Field(label, options.Count > 0 ? "select" : "text", null, false, options, help.Length > 0 ? help : null, _keys);
        DistinctOptionValues(built);
        return NewField(form, pf, built, label);
    }

    /// <summary>
    /// The organisation's field a plan field is, by normalised label: its own or the known label the plan names, exactly
    /// first; then a near match of the same kind of value — the label written a little differently, or, for values as
    /// specific as a national code, the known label within it («کد ملی متقاضی»). A near match is used once.
    /// </summary>
    /// <param name="otherMoney">It is an amount in another money: never a field of money, which is in rials.</param>
    /// <param name="chosen">The text says what it is chosen from, or goes by what was chosen («نوع وام» of «وام ضروری … وام مسکن …»): never a row of another form's list, of which a
    /// condition knows only whether it was filled in.</param>
    private KnownField? Canonical(string label, string? existingLabel, string type, bool otherMoney, bool chosen)
    {
        var names = new[] { existingLabel, label }.Select(PersianText.Clean).Where(n => n.Length > 0).Distinct().ToList();
        var fields = otherMoney || chosen ? catalog.Fields.Where(k => !(otherMoney && k.Type == "currency" || chosen && k.Type == "lookup")).ToList() : catalog.Fields;
        foreach (var n in names)
        {
            var norm = ComposerText.Norm(n);
            if (fields.FirstOrDefault(k => ComposerText.Norm(k.Label) == norm || ComposerText.Norm(k.NormalizedLabel) == norm) is { } exact) return exact;
        }
        var family = Family(type);
        double Score(string n, string known)
        {
            var sim = ComposerText.Similarity(n, known);
            if (sim >= 0.75) return sim;
            // «شماره حساب صادرکننده» is the organisation's «شماره حساب» of somebody
            if (known.Contains(' ') && ComposerText.Norm(known) is var head && head.Contains(' ') && ComposerText.Norm(n).StartsWith(head + " ", StringComparison.Ordinal)) return Math.Max(sim, 0.6);
            return SpecificFamilies.Contains(family) && (ComposerText.ContainsWords(n, known) || ComposerText.ContainsWords(known, n)) ? Math.Max(sim, 0.5) : 0;
        }
        var best = fields
            .Where(k => !_nearUsed.Contains(k) && Family(k.Type) == family)
            .Select(k => (k, score: names.Max(n => Score(n, k.Label))))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenByDescending(x => x.k.Count).ThenBy(x => x.k.Label, StringComparer.Ordinal)
            .Select(x => x.k)
            .FirstOrDefault();
        if (best is not null) _nearUsed.Add(best);
        return best;
    }

    /// <summary>A condition of the plan compares it with a value.</summary>
    private bool Weighed(string label) => Reading.TextEvidence.Conditions(PlanParser.Flatten(plan.Steps)).Any(c => PlanParser.SameLabel(c.Field, label) && c.Op is not (ConditionOps.Empty or ConditionOps.NotEmpty) && (c.Value is not null || c.Values.Count > 0));

    /// <summary>The type a plan field ends up with before canonicalisation, as <c>FormAi</c> decides it from the label.</summary>
    private static string EffectiveType(string label, string? type)
    {
        var t = string.IsNullOrWhiteSpace(type) ? "text" : type.Trim();
        var (suggested, _, options) = FormAi.Suggest(label);
        if (suggested is not null && t is "text" or "number") return suggested;
        return t == "text" && options is not null ? "radio" : t;
    }

    /// <summary>Kinds of values that may stand for one another when labels are close.</summary>
    private static string Family(string? type) => type switch
    {
        "text" or "textarea" or "richtext" => "text",
        "number" or "currency" or "percent" => "number",
        "rating" or "slider" => "rating",
        "date" or "datetime" => "date",
        "select" or "radio" => "choice",
        "multiselect" or "checkboxes" => "multi",
        "checkbox" or "switch" => "boolean",
        "file" or "files" => "file",
        "image" or "signature" => "image",
        "user" or "users" => "user",
        null => "text",
        _ => type,
    };

    /// <summary>A known definition reduced to what describes the value (<see cref="PortableProperties"/>), or null when it cannot
    /// leave its form: a computed or layout type, a choice without options, a list reference to a form the person may
    /// not browse.</summary>
    private JsonObject? Portable(JsonObject definition, string type)
    {
        var t = definition["type"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : type;
        if (!FieldTypes.Known(t) || NotPortable.Contains(t)) return null;
        var o = new JsonObject { ["type"] = t };
        foreach (var p in PortableProperties)
            if (definition[p] is { } node) o[p] = node.DeepClone();
        if (o["validation"] is JsonObject validation)
        {
            validation.Remove("expr");
            validation.Remove("exprMessage");
            if (validation.Count == 0) o.Remove("validation");
        }
        if (definition["optionsSource"] is JsonObject source && J.Str(source, "formKey") is { } formKey && catalog.Forms.Any(f => f.Key == formKey))
            o["optionsSource"] = new JsonObject
            {
                ["formKey"] = formKey, ["valueField"] = source["valueField"]?.DeepClone(), ["labelField"] = source["labelField"]?.DeepClone(),
            };
        if (t == "lookup" && o["optionsSource"] is null) return null;
        if (FieldTypes.Choice.Contains(t) && o["options"] is not JsonArray { Count: > 0 } && o["optionsSource"] is null) return null;
        return o;
    }

    /// <summary>A definition with its key, label and help first, as the designer writes fields.</summary>
    private static JsonObject Keyed(JsonObject definition, string key, string label, string? help)
    {
        var o = new JsonObject { ["type"] = definition["type"]?.DeepClone(), ["key"] = key, ["label"] = label };
        foreach (var (k, v) in definition)
            if (k is not ("type" or "key" or "label" or "required")) o[k] = v?.DeepClone();
        if (!string.IsNullOrWhiteSpace(help)) o["help"] = help;
        return o;
    }

    private FieldInfo NewField(FormInfo form, PlanField? pf, JsonObject def, string label)
    {
        // (the form it came from is gone or no longer theirs: the mark it had there stays)
        if (pf?.Sensitive == true && !J.Bool(def, "sensitive"))
        {
            def["sensitive"] = true;
            def["mask"] ??= "last4";
        }
        var f = new FieldInfo
        {
            Form = form, Plan = pf, Key = J.Str(def, "key") ?? "", Label = label, Type = J.Str(def, "type") ?? "text",
            Required = pf?.Required == true, Sensitive = J.Bool(def, "sensitive"), Options = OptionsOf(def["options"]), Definition = def,
        };
        Alias(f, label, pf?.Label, pf?.Existing);
        return f;
    }

    private static void Alias(FieldInfo f, params string?[] names)
    {
        foreach (var n in names.Select(PersianText.Clean).Where(n => n.Length > 0))
            if (!f.Aliases.Contains(n)) f.Aliases.Add(n);
    }

    private static List<(string Value, string Label)> OptionsOf(JsonNode? options) =>
        (options as JsonArray ?? []).OfType<JsonObject>()
            .Select(o => (Value: J.Str(o, "value") ?? "", Label: J.Str(o, "label") ?? J.Str(o, "value") ?? ""))
            .Where(o => o.Value.Length > 0)
            .ToList();

    /// <summary>Option values are made from labels; two labels that read alike must not become one value.</summary>
    private static void DistinctOptionValues(JsonObject def)
    {
        if (def["options"] is not JsonArray options) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in options.OfType<JsonObject>())
        {
            var v = J.Str(o, "value") is { Length: > 0 } s ? s : "o";
            var candidate = v;
            for (var i = 2; !seen.Add(candidate); i++) candidate = v + i;
            o["value"] = candidate;
        }
    }

    /// <summary>What the plan says of a field beside its name: from where to where a number may be, how long a text, what stands there at first.</summary>
    private void Settings(JsonObject def, PlanField pf, string label, FormInfo form)
    {
        Range(def, pf, label, form);
        Length(def, pf, label, form);
        First(def, pf, label, form);
    }

    /// <summary>The fewest and the most letters, for texts; what has a check of its own («کد ملی») keeps to that.</summary>
    private void Length(JsonObject def, PlanField pf, string label, FormInfo form)
    {
        if (pf.MinLength is null && pf.MaxLength is null || J.Str(def, "type") is not { } type || DigitTypes.Contains(type) || type == "email") return;
        if (type is not ("text" or "textarea" or "richtext") || pf.MinLength > pf.MaxLength)
        {
            Warning($"طول «{label}» نادیده گرفته شد: {(pf.MinLength > pf.MaxLength ? "کمترین آن از بیشترین آن بیشتر است" : "فقط برای متن است")}.", form.Ref);
            return;
        }
        var validation = def["validation"] as JsonObject ?? new JsonObject();
        if (pf.MinLength is { } least and > 0) validation["minLength"] = least;
        if (pf.MaxLength is { } most) validation["maxLength"] = most;
        def["validation"] = validation;
    }

    /// <summary>What stands in a field at first: a choice by its label, a number, yes or no, the day, whoever fills the form, or the words themselves.</summary>
    private void First(JsonObject def, PlanField pf, string label, FormInfo form)
    {
        if (PersianText.Clean(pf.Default) is not { Length: > 0 } given) return;
        var said = ComposerText.Norm(given);
        var type = J.Str(def, "type") ?? "text";
        JsonNode? value = null;
        if (FieldTypes.Choice.Contains(type))
        {
            var chosen = OptionsOf(def["options"]).Where(o => ComposerText.Norm(o.Label) == said || o.Value == given).Select(o => o.Value).ToList();
            value = chosen.Count == 0 ? null : FieldTypes.Arrays.Contains(type) ? new JsonArray([.. chosen.Select(v => (JsonNode?)v)]) : chosen[0];
        }
        else if (FieldTypes.Numeric.Contains(type)) value = PersianAmount.TryParse(given, out var n) ? JsonValue.Create(type == "currency" && n.Toman ? n.Value * 10 : n.Value) : null;
        else if (FieldTypes.Boolean.Contains(type)) value = IsWord(given, YesWords) || said is "فعال" or "روشن" ? true : IsWord(given, NoWords) || said is "غیرفعال" or "خاموش" ? false : null;
        else if (type is "date" or "datetime" && said is "امروز" or "تاریخ امروز" or "روز جاری" or "تاریخ روز" or "همان روز" or "الان" or "اکنون") { def["defaultExpr"] = type == "date" ? "today()" : "now()"; return; }
        else if (type == "date") value = Day(given);
        else if (type == "user" && said is "خودش" or "خود کاربر" or "کاربر جاری" or "خود متقاضی" or "متقاضی" or "ثبتکننده" or "ثبت کننده") { def["defaultExpr"] = "currentUser()"; return; }
        else if (type == "orgUnit" && said is "واحد خودش" or "واحد متقاضی" or "واحد کاربر" or "واحد خود کاربر" or "واحد جاری") { def["defaultExpr"] = "currentUnit()"; return; }
        else if (type is "text" or "textarea" or "phone" or "email") value = given;
        if (value is null) Warning($"مقدار پیش‌فرض «{given}» برای «{label}» گذاشته نشد؛ {(FieldTypes.Choice.Contains(type) ? "از گزینه‌هایش نیست" : $"برای {TypeLabel(type)} خوانا نیست")}.", form.Ref);
        else def["default"] = value;
    }

    /// <summary>The plan's lower and upper bounds: of a number, or of how many a field that takes several holds («سه پیش‌فاکتور»).</summary>
    private void Range(JsonObject def, PlanField pf, string label, FormInfo form)
    {
        if (pf.Min is null && pf.Max is null) return;
        var type = J.Str(def, "type") ?? "";
        if (!FieldTypes.Numeric.Contains(type) && !(FieldTypes.Multiple.Contains(type) && (pf.Min ?? 0) >= 0 && (pf.Min ?? 0) % 1 == 0 && (pf.Max ?? 1) >= 1 && (pf.Max ?? 1) % 1 == 0))
        {
            Warning($"کمینه و بیشینهٔ «{label}» نادیده گرفته شد: فقط برای عدد، مبلغ و فیلدهای چندتایی است.", form.Ref);
            return;
        }
        if (pf.Min > pf.Max)
        {
            Warning($"کمینهٔ «{label}» از بیشینه‌اش بیشتر است؛ هیچ‌کدام گذاشته نشد.", form.Ref);
            return;
        }
        var validation = def["validation"] as JsonObject ?? new JsonObject();
        if (pf.Min is { } min) validation["min"] = min;
        if (pf.Max is { } max) validation["max"] = max;
        def["validation"] = validation;
    }

    /// <summary>A field key not taken in the composition (case variables are one namespace) and valid for forms.</summary>
    private string UniqueKey(string key)
    {
        if (!FormLinter.KeyRe().IsMatch(key) || ExprRunner.Reserved.Contains(key)) key = "field";
        // decision_<step> is where a decision table's result goes
        if (key.StartsWith("decision_", StringComparison.Ordinal)) key = "f" + key;
        var candidate = key;
        for (var i = 2; !_keys.Add(candidate); i++) candidate = key + i;
        return candidate;
    }

    private static string TypeLabel(string type) => FieldTypes.Labels.GetValueOrDefault(type, type);

    // ------------------------------------------------------------------------------------------ who enters what
    /// <summary>
    /// Who enters each field: a step form's fields its steps; a case field the step the plan names, the steps whose
    /// <see cref="PlanStep.Fills"/> name it, and otherwise the initiator at the start. <see cref="PlanStep.Hides"/> hides
    /// fields from a step's performer.
    /// </summary>
    private void AttachFields()
    {
        foreach (var form in _forms)
            foreach (var f in form.Fields)
            {
                if (form.Role == FormRoles.Step)
                {
                    f.FilledBy.AddRange(form.Steps);
                    continue;
                }
                var at = PersianText.Clean(f.Plan?.Step);
                if (at.Length == 0) continue;
                if (at.Equals("start", StringComparison.OrdinalIgnoreCase) || ComposerText.Norm(at) == ComposerText.Norm("شروع"))
                {
                    f.AtStart = true;
                    continue;
                }
                var s = StepById(at);
                if (s is null) Error("bad_field", $"«{f.Label}» به مرحلهٔ «{at}» نسبت داده شده که در روال نیست.", form.Ref);
                else if (!s.Person) Error("bad_field", $"«{f.Label}» را «{s.Name}» وارد می‌کند که کسی انجامش نمی‌دهد.", form.Ref);
                else if (s.StepForm is not null) Warning($"«{s.Name}» فرم خودش را دارد؛ «{f.Label}» از فرم پرونده در آن مرحله وارد نمی‌شود.", s.Id);
                else
                {
                    Filler(f, s);
                    continue;
                }
                f.AtStart = true;
            }

        foreach (var s in _all)
        {
            foreach (var raw in s.Plan.Fills ?? [])
            {
                var label = PersianText.Clean(raw);
                if (label.Length == 0) continue;
                var f = FindField(label, s.StepForm);
                if (f is null)
                {
                    if (DroppedFrom(label) is { } form)
                        Info($"«{label}» در فرم «{form.Title}» نیست (آن را بدون این اطلاعات برگزیدید)؛ «{s.Name}» آن را وارد نمی‌کند.", s.Id);
                    else Error("unknown_fill", $"«{s.Name}» اطلاعات «{label}» را وارد می‌کند، اما چنین اطلاعاتی در فرم‌ها نیست.", s.Id);
                    continue;
                }
                if (!s.Person) Warning($"«{s.Name}» کسی ندارد که «{label}» را وارد کند؛ نادیده گرفته شد.", s.Id);
                else if (f.Form.Role == FormRoles.Step && !f.Form.Steps.Contains(s))
                    Warning($"«{label}» در فرم مرحلهٔ «{f.Form.Title}» است؛ «{s.Name}» آن را وارد نمی‌کند.", s.Id);
                else if (f.Form == _case && s.StepForm is not null)
                    Warning($"«{s.Name}» فرم خودش را دارد؛ «{label}» از فرم پرونده در آن مرحله وارد نمی‌شود.", s.Id);
                else Filler(f, s);
            }
            foreach (var raw in s.Plan.Hides ?? [])
            {
                var label = PersianText.Clean(raw);
                if (label.Length == 0) continue;
                var f = FindField(label, s.StepForm);
                if (f is null)
                {
                    if (DroppedFrom(label) is null) Warning($"«{s.Name}» «{label}» را پنهان می‌کند، اما چنین اطلاعاتی در فرم‌ها نیست.", s.Id);
                    continue;
                }
                if (f.FilledBy.Contains(s)) Warning($"«{s.Name}» «{label}» را هم وارد می‌کند و هم پنهان؛ وارد کردن ماند.", s.Id);
                else if (!s.Hides.Contains(f)) s.Hides.Add(f);
            }
        }
        // nobody enters it later: the initiator does, on the start form
        foreach (var f in _case.Fields)
            if (f.FilledBy.Count == 0) f.AtStart = true;
    }

    private static void Filler(FieldInfo f, StepInfo s)
    {
        if (!f.FilledBy.Contains(s)) f.FilledBy.Add(s);
    }

    /// <summary>A field by any of its labels or its key: in the step's own form first, then the case form, then the rest.</summary>
    private FieldInfo? FindField(string label, FormInfo? prefer)
    {
        var n = ComposerText.Norm(label);
        if (n.Length == 0) return null;
        var order = (prefer is null ? [] : new[] { prefer }).Append(_case).Concat(_forms).Distinct();
        foreach (var form in order)
            if (form.Fields.FirstOrDefault(f => f.Aliases.Any(a => ComposerText.Norm(a) == n) || f.Key == label.Trim()) is { } hit) return hit;
        // «شناسه ملی» for «شناسه ملی شرکت»: the one field whose label holds the words, or that the words hold
        var near = order.SelectMany(f => f.Fields).Distinct()
            .Where(f => f.Aliases.Any(a => ComposerText.ContainsWords(a, label) || ComposerText.ContainsWords(label, a) && ComposerText.Words(a).Length >= 2))
            .ToList();
        return near is [var one] ? one : null;
    }

    /// <summary>checkbox when a condition of the plan reads this label as yes/no, number when it compares it with
    /// more/less than; null otherwise.</summary>
    private string? ConditionUse(string label)
    {
        var ops = new List<string>();
        void Walk(PlanCondition? c)
        {
            if (c is null) return;
            foreach (var x in c.All.Concat(c.Any)) Walk(x);
            if (c.Field is { } f && c.Op is { } op && ComposerText.Norm(f) == ComposerText.Norm(label)) ops.Add(op);
        }
        foreach (var s in _all)
        {
            Walk(s.Plan.OnlyIf);
            foreach (var b in s.Plan.Branches ?? []) Walk(b?.When);
        }
        if (ops.Count == 0) return null;
        if (ops.All(o => o is ConditionOps.IsTrue or ConditionOps.IsFalse)) return "checkbox";
        if (ops.All(o => o is ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte)) return "number";
        return null;
    }

    private FormInfo? DroppedFrom(string label) =>
        _forms.FirstOrDefault(f => f.Dropped.Any(d => ComposerText.Norm(d) == ComposerText.Norm(label)));

    // ------------------------------------------------------------------------------------------ keys, schemas, lint
    /// <summary>New forms are keyed after the process (<c>&lt;processKey&gt;-case</c>, <c>&lt;processKey&gt;-&lt;ref&gt;</c>),
    /// never a key commit found taken or a form the person can see.</summary>
    private void AssignFormKeys()
    {
        var taken = new HashSet<string>(options.TakenFormKeys ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var f in catalog.Forms) taken.Add(f.Key);
        foreach (var f in _forms.Where(f => !f.IsNew)) taken.Add(f.Key);
        var root = _processKey.Length > 48 ? _processKey[..48].TrimEnd('-', '_') : _processKey;
        foreach (var form in _forms.Where(f => f.IsNew))
        {
            var suffix = form.Role == FormRoles.Case ? "case" : RefSlug(form.Ref);
            form.Key = UniqueText($"{root}-{suffix}", taken, 61);
        }
    }

    private static string RefSlug(string reference)
    {
        var s = new string(reference.ToLowerInvariant().Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_').ToArray());
        if (s.Length == 0) s = "form";
        if (s == "case") s = "step";
        return s.Length > 10 ? s[..10] : s;
    }

    /// <summary>The key itself when free, else with «-2», «-3» …, within <paramref name="max"/> characters.</summary>
    private static string UniqueText(string key, ISet<string> taken, int max)
    {
        var candidate = key.Length > max ? key[..max] : key;
        for (var i = 2; taken.Contains(candidate); i++)
        {
            var suffix = "-" + i;
            candidate = (key.Length + suffix.Length > max ? key[..(max - suffix.Length)] : key) + suffix;
        }
        taken.Add(candidate);
        return candidate;
    }

    /// <summary>The schema of a new form — form-level «required» only for what the initiator enters at the start (later
    /// fields are required by their step's state) — checked with the form designer's linter.</summary>
    private void FinishSchema(FormInfo form)
    {
        foreach (var f in form.Fields)
        {
            var def = f.Definition!;
            if (form.Role == FormRoles.Case && f.EnteredBy is null && f.Required) def["required"] = true;
            else def.Remove("required");
        }
        var sections = form.Sections.Where(s => s.Fields.Count > 0).ToList();
        JsonArray components;
        if (sections.Count <= 1) components = new JsonArray(form.Fields.Select(f => (JsonNode?)f.Definition!.DeepClone()).ToArray());
        else
        {
            var keys = new HashSet<string>(form.Fields.Select(f => f.Key), StringComparer.Ordinal);
            components = [];
            foreach (var (title, fields) in sections)
            {
                var key = "section" + (components.Count + 1);
                var candidate = key;
                for (var i = 2; !keys.Add(candidate); i++) candidate = key + "x" + i;
                components.Add(new JsonObject
                {
                    ["type"] = "section", ["key"] = candidate, ["label"] = title,
                    ["components"] = new JsonArray(fields.Select(f => (JsonNode?)f.Definition!.DeepClone()).ToArray()),
                });
            }
        }
        form.Schema = new JsonObject { ["components"] = components };
        if (form.Fields.Count == 0)
        {
            Error("no_fields", form.Role == FormRoles.Case
                ? "فرم پرونده هیچ اطلاعاتی ندارد؛ دست‌کم اطلاعاتی که درخواست‌کننده وارد می‌کند لازم است."
                : $"فرم «{form.Title}» هیچ اطلاعاتی ندارد.", form.Ref);
            return;
        }
        foreach (var issue in FormLinter.Lint(form.Schema.DeepClone(), SourceForm))
        {
            if (issue.Severity == "error") Error("bad_field", $"فرم «{form.Title}»: {issue.Message}", form.Ref);
            else Warning($"فرم «{form.Title}»: {issue.Message}", form.Ref);
        }
    }

    /// <summary>A published form of the snapshot as the form linter reads lookup sources.</summary>
    private ParsedSchema? SourceForm(string key)
    {
        if (catalog.Forms.FirstOrDefault(f => f.Key == key) is not { } form) return null;
        var components = new JsonArray();
        foreach (var cf in form.Fields)
        {
            var d = (JsonObject)cf.Definition.DeepClone();
            d["key"] ??= cf.Key;
            d["type"] ??= cf.Type;
            d["label"] ??= cf.Label;
            if (cf.Sensitive) d["sensitive"] = true;
            components.Add(d);
        }
        return ParsedSchema.Parse(new JsonObject { ["components"] = components });
    }

    // ------------------------------------------------------------------------------------------ field states (§3.2)
    /// <summary>
    /// Field states at the start event and at every person's step: what a step enters is editable (required when the
    /// field is), what was entered before it read-only, what comes later hidden, and what it hides hidden. The start
    /// shows the start fields and hides every later one.
    /// </summary>
    private void ComputeStates()
    {
        foreach (var f in _case.Fields)
            _startStates.Add((f, f.EnteredBy is null ? (f.Worked ? "readonly" : f.Required ? "required" : "editable") : "hidden"));
        foreach (var s in _all.Where(x => x.Person))
            foreach (var f in (s.StepForm ?? _case).Fields)
            {
                string state;
                if (f.FilledBy.Contains(s)) state = f.Worked ? "readonly" : f.Required ? "required" : "editable";
                else if (s.Hides.Contains(f)) state = "hidden";
                else if (f.EnteredBy is null || f.FilledBy.Any(x => Precedes(x, s))) state = "readonly";
                else state = "hidden";
                s.States.Add((f, state));
            }
    }

    private static JsonObject StatesJson(IEnumerable<(FieldInfo Field, string State)> states)
    {
        var o = new JsonObject();
        foreach (var (f, state) in states) o[f.Key] = state;
        return o;
    }
}
