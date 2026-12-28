using Raval.Modules.Composer;
using Raval.Modules.Composer.Catalog;

namespace Raval.Tests.Composer.Knowledge;

/// <summary>
/// How strongly a text mentions a name (<see cref="ComposerDirectory.Mention"/>, what the directory's hints are ranked by): read once for
/// thousands of names, it scores as it did when each name read the whole text and every run of its words again.
/// </summary>
public class MentionTests
{
    /// <summary>The scores as they were made before: each name against every run of as many words of the text.</summary>
    private static double Before(string text, string name)
    {
        string[] leading = [.. new[] { "گروه", "واحد", "اعضای", "اعضا", "یکی از", "کارکنان", "همکاران" }.Select(ComposerText.Norm)];
        string Strip(string s)
        {
            s = ComposerText.Norm(s);
            var changed = true;
            while (changed && s.Length > 0)
            {
                changed = false;
                foreach (var w in leading)
                {
                    if (w.Length > 0 && s.StartsWith(w + " ", StringComparison.Ordinal)) { s = s[(w.Length + 1)..]; changed = true; }
                    else if (w.Length > 0 && s == w) { s = ""; changed = true; }
                }
            }
            return s;
        }
        var n = ComposerText.Norm(name);
        if (n.Length < 2) return 0;
        if (ComposerText.ContainsWords(text, n)) return 1;
        var bare = Strip(n);
        if (bare.Length >= 3 && bare != n && ComposerText.ContainsWords(text, bare)) return 0.95;
        var words = ComposerText.Words(text);
        var size = n.Split(' ').Length;
        var best = 0.0;
        for (var i = 0; i + size <= words.Length; i++) best = Math.Max(best, ComposerText.Similarity(string.Join(' ', words[i..(i + size)]), n));
        return best >= 0.7 ? best * 0.9 : 0;
    }

    private const string Text = """
        درخواست وام قرض‌الحسنه را کارمند در سامانه ثبت می‌کند و مبلغ، مدت بازپرداخت و نام ضامن را وارد می‌کند. سپس رئیس شعبه ونک آن را بررسی
        می‌کند؛ اگر مبلغ بیش از ۵۰۰ میلیون ریال بود، کمیته اعتبارات منطقه تهران و کارشناسان حقوقی (گروه حقوقی) نظر می‌دهند. در پایان اداره
        اعتبرات نتیجه را به متقاضی پیامک می‌کند و واحد بایگانی پرونده را می‌بندد. «میز خدمت فناوری‌اطلاعات» هم باخبر می‌شود — شعبهٔ مرکزی، شعبه‌ی
        ونک، شعبه 12 و  اداره   امور شعب.
        """;

    private static readonly string[] Names =
    [
        "رئیس شعبه", "شعبه ونک", "شعبه‌ی ونک", "شعبه ونك", "کمیته اعتبارات", "کمیته اعتباری", "اداره اعتبارات", "اداره اعتبارت", "گروه حقوقی",
        "گروه کارشناسان حقوقی", "واحد بایگانی", "بایگانی", "میز خدمت فناوری اطلاعات", "میز خدمت فناوری‌اطلاعات", "شعبه مرکزی", "شعبه 12",
        "شعبه ۱۲", "اداره امور شعب", "امور شعب", "منطقه تهران", "منطقه ۳ تهران", "ضامن", "و", "ش", "", "  ", "ab", "AB", "گروه", "واحد گروه",
        "یکی از کارکنان اداره اعتبارات", "کارکنان", "اداره کل فناوری اطلاعات و ارتباطات استان تهران", "قرض الحسنه", "قرض‌الحسنه",
        "درخواست وام قرض الحسنه را کارمند", "پیامک", "پیامک می کند", "ونک", "ونکک", "مركزي", "شعبهٔ مرکزی",
    ];

    [Fact]
    public void A_name_is_scored_as_before_in_a_text()
    {
        foreach (var name in Names)
            Assert.True(Before(Text, name) == ComposerDirectory.Mention(Text, name), $"«{name}»: {Before(Text, name)} ≠ {ComposerDirectory.Mention(Text, name)}");
        Assert.Equal([1, 1, 0.95, 0], new[] { "شعبه ونک", "گروه حقوقی", "گروه کمیته اعتبارات", "اداره تدارکات" }.Select(n => ComposerDirectory.Mention(Text, n)));
        // «اداره اعتبرات» of the text, misspelt
        Assert.InRange(ComposerDirectory.Mention(Text, "اداره اعتبارات"), 0.63, 0.9);
    }

    /// <summary>Texts and names made at random of a few letters, spaces and signs, names often runs of the text with a letter changed.</summary>
    [Fact]
    public void Names_made_at_random_are_scored_as_before()
    {
        var random = new Random(1404);
        const string letters = "ابپتسشعکگلمنوهیيكةۀئؤأءًٌ";
        string Word(int max) => new([.. Enumerable.Range(0, random.Next(1, max + 1)).Select(_ => letters[random.Next(letters.Length)])]);
        string Gap() => random.Next(12) switch { 0 => "  ", 1 => "\u200c", 2 => "، ", 3 => " - ", 4 => "\n", _ => " " };
        var kinds = new Dictionary<string, int>();
        for (var round = 0; round < 300; round++)
        {
            var words = Enumerable.Range(0, random.Next(0, 40)).Select(_ => Word(6)).ToList();
            if (random.Next(4) == 0) words.Insert(random.Next(words.Count + 1), "گروه");
            var text = string.Concat(words.Select(w => w + Gap()));
            for (var k = 0; k < 20; k++)
            {
                string name;
                if (words.Count > 0 && random.Next(3) > 0)
                {
                    var at = random.Next(words.Count);
                    var run = words.Skip(at).Take(random.Next(1, 5)).ToList();
                    if (random.Next(2) == 0) { var w = random.Next(run.Count); var cut = random.Next(run[w].Length); run[w] = run[w][..cut] + letters[random.Next(letters.Length)] + run[w][(cut + 1)..]; }
                    name = (random.Next(5) == 0 ? "واحد " : "") + string.Join(random.Next(4) == 0 ? "\u200c" : " ", run);
                }
                else name = string.Join(" ", Enumerable.Range(0, random.Next(1, 4)).Select(_ => Word(5)));
                var score = ComposerDirectory.Mention(text, name);
                Assert.True(Before(text, name) == score, $"«{name}» in «{text}»: {Before(text, name)} ≠ {score}");
                var kind = score switch { 0 => "none", 1 => "said", 0.95 => "bare", _ => "near" };
                kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
            }
        }
        // (each way of scoring is tried, a near run of words most)
        Assert.True(kinds.GetValueOrDefault("near") >= 300 && kinds.GetValueOrDefault("said") >= 300 && kinds.GetValueOrDefault("bare") >= 10 && kinds.GetValueOrDefault("none") >= 300,
            string.Join(", ", kinds.Select(k => $"{k.Key} {k.Value}")));
    }
}
