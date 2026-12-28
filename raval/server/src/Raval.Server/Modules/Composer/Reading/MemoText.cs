using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// How official letters and circulars tell a process (docs/spec/COMPOSER.md §2.1): «تصویب اعتبارات تا سقف معادل پانصد هزار یورو در صلاحیت کمیته اعتباری منطقه بوده و مبالغ مازاد بر آن، پس از کمیته منطقه، می‌بایست به
/// تصویب کمیسیون عالی اعتبارات نیز برسد»، «مراتب به شعبه و از طریق پیامک به نماینده شرکت اعلام می‌گردد»، «پیش از طرح موضوع در کمیته، …». Each is told plainly, for the readings after it.
/// </summary>
internal static partial class MemoText
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string Word = @"[\p{L}\u200c]+";
    private const string Coin = @"(?:تومان|تومن|ریال|یورو|دلار|درهم|یوان|پوند|لیر)";
    private const string Sum = @"[^.؛\n،,()]{2,60}?\s{1,3}" + Coin;
    /// <summary>Somebody by a title of a few words.</summary>
    private const string Who = @"[^.؛\n،,()]{3,50}?";

    /// <summary>«… تا سقف X در صلاحیت A بوده و مبالغ مازاد بر آن، پس از A، به تصویب B نیز برسد»: the second besides the first.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛\n])\s{0,3})(?<h>(?:تصویب|تأیید|تایید|بررسی و تصویب|اعطای|پرداخت|موافقت\s{1,3}با)" + End + @"[^.؛\n،,()]{0,60}?)\s{1,3}تا\s{1,3}(?:(?:سقف|مبلغ|میزان|حد)\s{1,3})?(?:معادل\s{1,3})?(?<a>" + Sum + @")\s{1,3}(?:در\s{1,3}(?:حدود\s{1,3}|حیطه[\s\u200c]?ی?\s{1,3})?(?:صلاحیت|اختیار(?:ات)?)|بر\s{1,3}عهده[\s\u200c]?ی?|با)\s{1,3}(?<w>"
        + Who + @")\s{1,3}(?:است|بوده(?:\s{1,3}است)?|می[\s\u200c]?باشد|هست)\s{0,3}(?:[،,؛.]\s{0,3})?(?:و\s{1,3})?(?:(?:مبالغ|موارد|مبلغ|اعتبارات|تسهیلات|درخواست[\s\u200c]?های)\s{1,3})?(?:مازاد|بیش(?:تر)?|بالاتر|بیشتر)\s{1,3}(?:بر|از)\s{1,3}(?:آن|ان|این)(?:\s{1,3}(?:مبلغ|سقف|حد|میزان))?\s{0,3}(?:[،,]\s{0,3})?(?<p>(?:پس|بعد)\s{1,3}از\s{1,3}(?:تصویب\s{1,3}|تأیید\s{1,3}|تایید\s{1,3}|موافقت\s{1,3}|نظر\s{1,3})?(?:در\s{1,3})?" + Who + @"\s{0,3}[،,]\s{0,3})?(?:(?:می[\s\u200c]?بایست(?:ی)?|باید|بایستی|لازم\s{1,3}است)\s{1,3})?به\s{1,3}(?:تصویب|تأیید|تایید|امضای)\s{1,3}(?<b>"
        + Who + @")\s{1,3}(?:(?<t>نیز|هم)\s{1,3})?(?:برسد|می[\s\u200c]?رسد|خواهد\s{1,3}رسید|رسانده\s{1,3}(?:شود|می[\s\u200c]?شود))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Both();

    /// <summary>«… به شعبه و از طریق پیامک به نماینده شرکت اعلام می‌گردد»: each by its own way.</summary>
    [GeneratedRegex(Begin + @"(?<x>مراتب|نتیجه|موضوع|پاسخ|جواب|نتیجه\s{1,3}نهایی)\s{1,3}(?:را\s{1,3})?به\s{1,3}(?<a>" + Who + @")\s{1,3}و\s{1,3}(?:نیز\s{1,3})?(?:از\s{1,3}طریق|با|به[\s\u200c]?وسیله[\s\u200c]?ی?|طی)\s{1,3}(?<c>پیامک|ایمیل|پست\s{1,3}الکترونیک(?:ی)?|تلفن|نامه)\s{1,3}به\s{1,3}(?<b>" + Who + @")\s{1,3}(?:اعلام|ابلاغ|اطلاع\s{1,3}داده|اطلاع[\s\u200c]?رسانی|ارسال|منعکس)\s{1,3}(?<v>(?:می[\s\u200c]?)?(?:گردد|شود|کند|کنند|نماید)|خواهد\s{1,3}شد)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex EachWay();

    /// <summary>«پیش از طرح موضوع در کمیته،» where the committee is told of after it: the order the text has already.</summary>
    [GeneratedRegex(Begin + @"(?:پیش|قبل)\s{1,3}از\s{1,3}(?:طرح|ارائه|ارایه|ارجاع|ارسال|بررسی|رسیدگی|اعلام|رفتن)(?:\s{1,3}(?:آن|موضوع|پرونده|درخواست|مدارک|مورد|تقاضا))?\s{1,3}(?:در|به|توسط)\s{1,3}(?<w>(?:کمیته|کمیسیون|هیئت|هیأت|شورا|شورای|کارگروه|جلسه)(?:\s{1,3}" + Word + @"){0,3}?)\s{0,3}[،,]\s{0,3}", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex BeforeIt();

    /// <summary>A committee or a council by two words, and by more.</summary>
    [GeneratedRegex(Begin + @"(?<h>کمیته|کمیسیون|هیئت|هیأت|شورای|کارگروه)\s(?<x>" + Word + @")(?=\s{0,3}(?:[.؛\n،,:()]|$)|\s(?:را|رو|به|از|با|در|و|هم|نیز|تأیید|تایید|تصویب|تعیین|بررسی|رد|می|است|باید|که|تا)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ByTwo();

    /// <summary>The text told plainly; the same text where nothing of it is said that way.</summary>
    public static string Rewrite(string text)
    {
        text = FullNames(text);
        text = Both().Replace(text, m => m.Groups["t"].Success || m.Groups["p"].Success ? $"{m.Groups["w"].Value} تصویب می‌کند. اگر مبلغ بیشتر از {m.Groups["a"].Value} باشد، {m.Groups["b"].Value} هم تصویب می‌کند" : m.Value);
        text = EachWay().Replace(text, m => $"{m.Groups["x"].Value} به {m.Groups["a"].Value} اعلام می‌شود و به {m.Groups["b"].Value} {m.Groups["c"].Value} {(m.Groups["c"].Value is "تلفن" or "نامه" ? "زده" : "ارسال")} می‌شود");
        return BeforeIt().Replace(text, m => ComposerText.ContainsWords(text[..m.Index], m.Groups["w"].Value.Split(' ')[0]) ? m.Value : "");
    }

    /// <summary>«کمیته منطقه» after «کمیته اعتباری منطقه»: the one that was named in full, where there is one such.</summary>
    private static string FullNames(string text)
    {
        foreach (var g in ByTwo().Matches(text).Select(m => (Said: m.Value, Head: m.Groups["h"].Value, Last: m.Groups["x"].Value)).DistinctBy(x => x.Said).ToList())
        {
            if (ComposerText.Norm(g.Last) is var last && (last.Length < 3 || Lexicon.Finite.Contains(last) || Lexicon.Approve.Contains(last) || Lexicon.Review.Contains(last))) continue;
            var whole = Patterns.Matches(text, Begin + Regex.Escape(g.Head) + @"(?:\s(?!(?:و|یا|به|از|در|با|را|که|برای|تا|این|آن)" + End + ")" + Word + @"){1,3}\s" + Regex.Escape(g.Last) + End).Where(m => !Patterns.IsMatch(m.Value[g.Head.Length..], Begin + g.Head + End)).ToList();
            // (only where the whole name was said before the short one)
            if (whole.Select(m => m.Value).Distinct(StringComparer.Ordinal).ToList() is not [var full] || whole[0].Index > text.IndexOf(g.Said, StringComparison.Ordinal)) continue;
            text = Patterns.Replace(text, Begin + Regex.Escape(g.Said) + End, full);
        }
        return text;
    }
}
