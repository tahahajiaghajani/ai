using System.Text;
using Raval.Core.Persian;

namespace Raval.Core.Auth;

/// <summary>
/// Passwords that are guessed first, whatever the length and character rules say: a common word or name with digits and
/// symbols around it («Bank@1234», «P@ssw0rd2024», «Tehran1403!»), a keyboard row or a run of the alphabet or digits
/// («Qwerty!2024», «1q2w3e4r5t», «12345678901»), the same in Persian — typed with the Persian layout («ضصثقفغ») or a
/// Persian word typed with the Latin layout («fhk;1234» is «بانک1234», «vlcuf,v» is «رمزعبور») — and words the
/// organisation bans (its name, its brands: <see cref="Settings.SecuritySettings.PasswordBannedWords"/>), anywhere in
/// the password and in any of those spellings. The server is air-gapped: the list is built in, not looked up.
/// </summary>
public static class BannedPasswords
{
    /// <summary>Why the password is refused (null: it is not on any list).</summary>
    public static string? Why(string password, IEnumerable<string>? bannedWords = null)
    {
        var forms = Forms(password).ToList();
        foreach (var word in bannedWords ?? [])
        {
            var w = Simplify(word);
            if (w.Length < 3) continue;
            var spellings = new[] { w, Leet(w), ToLatinKeys(w), ToPersianKeys(w) }.Where(s => s.Length >= 3).Distinct().ToList();
            if (forms.Any(f => spellings.Any(s => f.Contains(s, StringComparison.Ordinal))))
                return $"گذرواژه نباید واژهٔ «{word.Trim()}» را داشته باشد.";
        }
        foreach (var f in forms)
        {
            // the word: from the first letter to the last; the shell: the digits and symbols around it
            var (start, end) = Letters(f);
            var core = f[start..end];
            var shell = f[..start] + f[end..];
            if (core.Length == 0 ? Trivial(f, 1) : Common.Contains(core) || Trivial(core, 4) || (core.Length < 4 && Trivial(shell, 1)))
                return "این گذرواژه رایج یا حدس‌زدنی است (واژه یا نامی پرکاربرد، الگوی صفحه‌کلید یا رشتهٔ پشت‌سرهم با چند عدد و نماد)؛ گذرواژهٔ دیگری برگزینید.";
        }
        return null;
    }

    /// <summary>From the first letter to after the last one (empty when there is none).</summary>
    private static (int Start, int End) Letters(string s)
    {
        var start = 0;
        var end = s.Length;
        while (start < end && !char.IsLetter(s[start])) start++;
        while (end > start && !char.IsLetter(s[end - 1])) end--;
        return (start, end);
    }

    /// <summary>The spellings a password is compared in: as typed, with the common letter-for-digit swaps undone, and
    /// as the same keys pressed with the other keyboard layout (Latin ↔ Persian).</summary>
    private static IEnumerable<string> Forms(string password)
    {
        var p = Simplify(password);
        var latin = ToLatinKeys(p);
        var persian = ToPersianKeys(p);
        return new[] { p, Leet(p), latin, Leet(latin), persian }.Distinct();
    }

    /// <summary>Lower case, Persian and Arabic digits as Latin ones, Arabic letters as Persian ones, no spaces or
    /// zero-width non-joiners.</summary>
    private static string Simplify(string s) => PersianText.Normalize(s).Replace(" ", "");

    /// <summary>«p@ssw0rd» → «password», «adm1n» → «admin»: only inside a word (digits added around it stay digits).</summary>
    private static string Leet(string s)
    {
        var (start, end) = Letters(s);
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
            sb.Append(i < start || i >= end ? s[i] : s[i] switch
            {
                '@' or '4' => 'a',
                '0' => 'o',
                '1' or '!' => 'i',
                '3' => 'e',
                '$' or '5' => 's',
                '7' => 't',
                '9' => 'g',
                _ => s[i],
            });
        return sb.ToString();
    }

    // the standard Persian layout (ISIRI 9147, as Windows' Persian keyboard) on the keys of a US keyboard
    private const string LatinKeys = "qwertyuiop[]asdfghjkl;'zxcvbnm,";
    private const string PersianKeys = "ضصثقفغعهخحجچشسیبلاتنمکگظطزرذدپو";

    /// <summary>Persian letters as the Latin keys that type them («بانک» → «fhk;»).</summary>
    private static string ToLatinKeys(string s) => Map(s, PersianKeys, LatinKeys, ('ژ', 'c'), ('آ', 'h'), ('ئ', 'm'));

    /// <summary>Latin keys as the Persian letters they type («fhk;» → «بانک»).</summary>
    private static string ToPersianKeys(string s) => Map(s, LatinKeys, PersianKeys, ('\\', 'پ'));

    private static string Map(string s, string from, string to, params (char From, char To)[] extra)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            var i = from.IndexOf(c);
            sb.Append(i >= 0 ? to[i] : extra.FirstOrDefault(e => e.From == c) is { From: not '\0' } x ? x.To : c);
        }
        return sb.ToString();
    }

    // runs people type: rows of the keyboard (the Persian rows are the same keys), the alphabet, the digits, and the
    // columns and zigzags of the number row
    private static readonly string[] Runs =
    [
        "qwertyuiop", "asdfghjkl;'", "zxcvbnm,./", "1234567890", "0123456789", "abcdefghijklmnopqrstuvwxyz",
        "1q2w3e4r5t6y7u8i9o0p", "1qaz2wsx3edc4rfv5tgb6yhn7ujm8ik,9ol.0p;/", "qazwsxedcrfvtgbyhnujmikolp", "q1w2e3r4t5y6u7i8o9p0",
    ];

    /// <summary>A run of the keyboard or the alphabet (either way, going round: «12345678901»), or a short unit
    /// repeated («1212», «abcabc», «aaaa»), of at least <paramref name="min"/> characters.</summary>
    private static bool Trivial(string s, int min)
    {
        if (s.Length < min) return false;
        var reversed = new string([.. s.Reverse()]);
        static bool InRun(string run, string t) =>
            string.Concat(Enumerable.Repeat(run, t.Length / run.Length + 2)).Contains(t, StringComparison.Ordinal);
        if (Runs.Any(r => InRun(r, s) || InRun(r, reversed))) return true;
        for (var unit = 1; unit <= Math.Min(4, s.Length / 2); unit++)
            if (s.Length % unit == 0 && Enumerable.Range(0, s.Length).All(i => s[i] == s[i % unit])) return true;
        return false;
    }

    /// <summary>Words and names that the most common passwords are made of (digits and symbols around them cut off),
    /// Latin and Persian; Persian words also match when typed with the Latin layout.</summary>
    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        // the world's most common
        "password", "passwd", "pass", "passw", "pwd", "qwerty", "qwertz", "azerty", "abc", "abcd", "iloveyou", "admin",
        "administrator", "root", "user", "guest", "test", "tester", "demo", "welcome", "letmein", "login", "master",
        "monkey", "dragon", "sunshine", "princess", "football", "baseball", "soccer", "superman", "batman", "shadow",
        "trustno", "freedom", "whatever", "hello", "secret", "changeme", "default", "manager", "system", "server",
        "oracle", "mysql", "postgres", "windows", "microsoft", "google", "samsung", "apple", "computer", "internet",
        "love", "lovely", "angel", "flower", "summer", "winter", "spring", "autumn", "michael", "jessica", "ashley",
        "charlie", "jordan", "hunter", "killer", "ninja", "mustang", "access", "starwars", "pokemon", "matrix", "banana",
        "cheese", "chocolate", "cookie", "pepper", "ginger", "zaq", "qwe", "asd", "zxc", "qwer", "asdf", "zxcv",
        "qazwsx", "zaqxsw", "aaa", "temp", "temporary", "new", "newpass", "mypass", "mypassword", "office", "company",
        "support", "service", "security", "private", "public", "bank", "banking", "raval",
        // Iranian banks, cities and the country
        "mellat", "melli", "saderat", "tejarat", "sepah", "maskan", "keshavarzi", "refah", "parsian", "pasargad", "saman",
        "eghtesad", "ayandeh", "sina", "shahr", "dey", "karafarin", "postbank", "tehran", "iran", "irani", "persia",
        "persian", "isfahan", "esfahan", "shiraz", "tabriz", "mashhad", "karaj", "qom", "ahvaz", "kerman", "yazd", "rasht",
        // greetings, faith and the most common given names, in Latin letters
        "salam", "khoda", "khodaya", "eshgh", "eshgham", "azizam", "ghalbam", "doostet", "yaali", "yahossein", "yazahra",
        "yamahdi", "ali", "reza", "mohammad", "mohamad", "mohammadreza", "mohammadali", "hossein", "hosein", "hasan",
        "hassan", "mahdi", "mehdi", "amir", "amirhossein", "amirali", "sara", "zahra", "fatemeh", "fateme", "maryam",
        "mina", "neda", "nima", "omid", "arash", "babak", "behnam", "hamid", "saeed", "said", "vahid", "majid", "javad",
        "ahmad", "alireza", "mohsen", "morteza", "mostafa", "hamed", "farhad", "parisa", "shirin", "leila", "narges",
        "roya", "yasaman", "yalda", "ehsan", "abbas", "mahmoud", "akbar", "iman", "peyman", "pouya", "parsa", "sajad",
        // the same in Persian (also caught when typed with the Latin layout)
        "رمز", "رمزعبور", "رمزورود", "گذرواژه", "کلمهعبور", "پسورد", "بانک", "ملت", "ملی", "صادرات", "تجارت", "سپه",
        "مسکن", "کشاورزی", "رفاه", "پارسیان", "پاسارگاد", "سامان", "اقتصادنوین", "اینده", "شهر", "دی", "ایران", "تهران",
        "اصفهان", "شیراز", "تبریز", "مشهد", "کرج", "قم", "اهواز", "کرمان", "یزد", "رشت", "سلام", "خدا", "خدایا", "عشق",
        "عشقم", "عزیزم", "قلبم", "دوستت", "یاعلی", "یاحسین", "یازهرا", "یامهدی", "علی", "رضا", "محمد", "محمدرضا",
        "محمدعلی", "حسین", "حسن", "مهدی", "امیر", "امیرحسین", "امیرعلی", "سارا", "زهرا", "فاطمه", "مریم", "مینا", "ندا",
        "نیما", "امید", "ارش", "بابک", "بهنام", "حمید", "سعید", "وحید", "مجید", "جواد", "احمد", "علیرضا", "محسن",
        "مرتضی", "مصطفی", "حامد", "فرهاد", "پریسا", "شیرین", "لیلا", "نرگس", "رویا", "یاسمن", "یلدا", "احسان", "عباس",
        "محمود", "اکبر", "ایمان", "پیمان", "پویا", "پارسا", "سجاد", "مدیر", "کاربر", "روال", "ادمین", "سیستم",
    };
}
