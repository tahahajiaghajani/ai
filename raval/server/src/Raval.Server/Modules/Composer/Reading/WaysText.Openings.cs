using System.Text;
using System.Text.RegularExpressions;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

// How a text says what a form holds beside whoever fills it, and what is done with what came of a case.
internal sealed partial class WaysText
{
    private static Way[] Openings() =>
    [
        // «… دوره ثبت می‌کند. فرم نام کارمند، نام دوره و هزینه دارد»، «در این فرم تاریخ، ساعت و دلیل پرسیده می‌شود»
        On("^ در? این/همین/ان? فرم/برگه/کاربرگ درخواست? ،? {x} دارد/داره/دارند", m => Fielded(m) ? $"فیلدهای فرم: {m["x"]}" : null),
        On("^ در/داخل/توی این/همین/ان? فرم/برگه/کاربرگ/گزارش/درخواست/نامه/پرونده درخواست/مربوط/مربوطه/ثبت? ،? {x} باید? پرسیده/نوشته/وارد/ثبت/درج/گرفته/تکمیل/پر/مشخص/ذکر می? شود/شوند/میشود/میشوند/بشود/گردد/میگردد/میشه/بشه", m => Fielded(m) ? $"فیلدهای فرم: {m["x"]}" : null),
        // «رئیس شعبه محل خرابی را می‌فرستد»، first of all: what they give
        On("^ {who} {l} را می? فرستد/میفرستد/بفرستد/فرسته/میفرسته/بفرسته/ارسال_کند/ارسال_می_کند/ارسال_میکند $", m => m.Early0 && m.Told("l") && !m.Holds("l", "نامه", "گزارش", "مدارک", "فایل", "عکس", "تصویر") ? $"{m["who"]} {m["l"]} را ثبت می‌کند" : null),
        On("^ {app} {l} را می? فرستد/میفرستد/بفرستد/فرسته/میفرسته/بفرسته/ارسال_کند/ارسال_می_کند/ارسال_میکند $", m => m.Early0 && m.Told("l") && !m.Holds("l", "نامه", "گزارش", "مدارک", "فایل", "عکس", "تصویر") ? $"{m["app"]} {m["l"]} را ثبت می‌کند" : null),
        // «نیاز به پذیرایی هم تیک بخورد»: a yes or no of the form
        On("^ {x} هم/نیز/را/با? تیک بخورد/بخوره/خورده_شود/زده_شود/بزند/بزنه/می_خورد/میخورد/داشته_باشد/باشد", m => m.Words("x").Count() <= 6 && m.Named("x") is null && !m.Holds("x", "را", "که", "اگر", "باید") ? $"فیلدهای فرم: {m["x"]} (بله/خیر)" : null),
        // «… بالای ۷۰ به کمیته می‌رود. بقیه با ذکر دلیل رد و به کارمند اعلام می‌شود»
        On("^ و? بقیه/سایر/سایرین/باقی/مابقی {things}? با_ذکر_دلیل/با_ذکر_علت/با_دلیل/با_ذکر_دلایل? رد می? شود/شوند/میشود/میشوند/شه/شن/میشه/میشن/بشود/بشوند/بشن/گردد/گردند و {rest$}", m => $"در غیر این صورت درخواست رد می‌شود و {m["rest"]}"),
        On("^ و? بقیه/سایر/سایرین/باقی/مابقی {things}? با_ذکر_دلیل/با_ذکر_علت/با_دلیل/با_ذکر_دلایل? رد می? شود/شوند/میشود/میشوند/شه/شن/میشه/میشن/بشود/بشوند/بشن/گردد/گردند $", _ => "در غیر این صورت درخواست رد می‌شود"),
        On("^ و? بقیه/سایر/سایرین/باقی/مابقی {things}? با_ذکر_دلیل/با_ذکر_علت/با_دلیل/با_ذکر_دلایل? رد و {rest$}", m => $"در غیر این صورت درخواست رد می‌شود و {m["rest"]}"),
        // «امتیاز بالای ۷۰ به کمیته می‌رود. در غیر این صورت …»: two ways of one thing
        On("^ {l} <over> {num} به {b$} . <else> {c$}", m => Two(m, "بیشتر از")),
        On("^ {l} <under> {num} به {b$} . <else> {c$}", m => Two(m, "کمتر از")),
        // «مدیر مالی: ثبت تاریخ تحویل و بارگذاری رسید»: what they do, by its nouns
        On("^ {who} ، ثبت/درج/ورود {x} و/، بارگذاری/آپلود/پیوست/ضمیمه/اسکن {y} $", m => Nouns(m, "x") && Nouns(m, "y") ? $"{m["who"]} {m["x"]} را ثبت و {m["y"]} را بارگذاری می‌کند" : null),
        On("^ {who} ، بارگذاری/آپلود/پیوست/ضمیمه/اسکن {x} و/، ثبت/درج/ورود {y} $", m => Nouns(m, "x") && Nouns(m, "y") ? $"{m["who"]} {m["x"]} را بارگذاری و {m["y"]} را ثبت می‌کند" : null),
        // «هر کدوم رد کردن فرایند تمومه و به کارمند خبر بده»
        On("^ هر_کدام/هر_یک/هر_کدوم/هرکدام/هرکدوم/هریک/هر_کس/هر_کی از? انها/اینها/ایشان? رد کرد/کردن/کردند/کنند/کند/کنن/کنه ،? {rest$}", m => $"اگر یکی از آن‌ها رد کند، {m["rest"]}"),
        // «بخشنامه برای همه رؤسای شعب ارسال می‌شود»: they are told
        On("^ {x} به/برای همه/کلیه/تمام/تمامی/همه_ی {who} ارسال/ابلاغ/فرستاده/اعلام <done>", m => m.Words("x").Count() <= 5 && m.Named("x") is null && !m.Holds("x", "را", "که", "و") && !m.DoesNext("who") ? $"به {m["who"]} اطلاع داده می‌شود" : null),
        // «اگر پرداخت دیر شد به مدیر مالی یادآوری شود»: past its deadline
        On("<if> {w} دیر شد/شود/بشود/بشه/انجام_شد/انجام_شود", _ => "اگر مهلت گذشت"),
        On("<if> {w} به تاخیر افتاد/بیفتد/خورد/بخورد/بیفته", _ => "اگر مهلت گذشت"),
        // «کارمند هم رضایت خود را اعلام می‌کند»: it may be refused
        On("^ {who} هم/نیز? رضایت/موافقت خود/خودش/خویش? را اعلام/ابراز <do>", m => m.Before is "اگر" or "چنانچه" or "وقتی" ? null : $"{m["who"]} تأیید می‌کند"),
        On("^ {app} هم/نیز? رضایت/موافقت خود/خودش/خویش? را اعلام/ابراز <do>", m => m.Before is "اگر" or "چنانچه" or "وقتی" ? null : $"{m["app"]} تأیید می‌کند"),
        // «مدیر امور شعب آن را بررسی و امضا می‌کند»: what is looked at first may be refused
        On("{who} {x}? بررسی/کنترل/مطالعه و امضا <do>", m => m.Words("x").Count() > 8 || m.Holds("x", "و", "که", "اگر") ? null : $"{m["who"]}{(m.Has("x") ? " " + m["x"] : "")} بررسی و تأیید می‌کند"),
        // «… به کارمند بگوید و تمام شود»: they are told
        On("به {app} می? گوید/میگوید/بگوید/گه/میگه/بگه/گویند/میگویند/بگویند/بگن $", m => $"به {m["app"]} اطلاع داده می‌شود"),
        On("به {app} می? گوید/میگوید/بگوید/گه/میگه/بگه/گویند/میگویند/بگویند/بگن و {rest$}", m => $"به {m["app"]} اطلاع داده می‌شود و {m["rest"]}"),
        // «اگر نبود، تا ۲ میلیون تومان را خودش تأیید کند و بیشتر از آن را مدیر روابط عمومی»: whoever was just spoken of
        On("تا {num} را? خودش/خود {ok} <do> ،? و? بیشتر/بالاتر/بیش از ان را? {who2} {ok2}? <do>? $", m => m.Last is { Length: > 0 } last ? $"تا {m["num"]} را {last} تأیید می‌کند و بیشتر از آن را {m["who2"]} تأیید می‌کند" : null),
        // «کارشناس ساختمان بازدید کند و برآورد هزینه بدهد»: what they say is written down
        On("برآورد {x}? می? دهد/میدهد/بدهد/ده/میده/بده/ارایه_دهد/ارایه_می_دهد/ارایه_میدهد/ارایه_کند", m => m.Words("x").Count() <= 4 && !m.Holds("x", "و", "را", "که", "به") ? $"برآورد{(m.Has("x") ? " " + m["x"] : "")} را ثبت می‌کند" : null),
        // «گردش کار انتخاب کارمند نمونه سه مرحله دارد»: its name, and what is told next
        On("^ {x} دو/سه/چهار/پنج/شش/هفت/هشت/2/3/4/5/6/7/8 مرحله/گام/قدم/بخش/مرحله_ای ی? اصلی? دارد/داره/است/دارند/هست/میباشد $", m => m.Words("x").Count() > 10 || m.Holds("x", "که", "را", "اگر", "به") ? null : m.First && m.Word("x") is not ("این" or "ان" or "کار") ? m["x"] : ""),
        // «پیمانکار انتخاب شود»: somebody chooses them, it is not said who
        On("^ {o}? ،? پیمانکار/فروشنده/تامین_کننده/مجری/برنده/مشاور انتخاب/تعیین <done> $", m => Chosen(m, "")),
        On("^ {o}? ،? پیمانکار/فروشنده/تامین_کننده/مجری/برنده/مشاور انتخاب/تعیین <done> و {rest$}", m => Chosen(m, " و " + m["rest"])),
        // «کمیته‌ای شامل مدیر مالی، مدیر امور شعب و …»: those people
        On("کمیته/گروه/تیم/هییت/هیئت/کارگروه/گروهی/تیمی/هییتی/هیئتی/کارگروهی ای? شامل/متشکل_از/مرکب_از/با_حضور/با_عضویت/به_عضویت {who}", m => m["who"]),
        // «یک پیامک تشکر برای مشتری برود»: they are told
        On("یک/یه? پیامک/ایمیل/پیام/اعلان {x}? برای/به {app} هم? می? رود/میرود/برود/ره/میره/بره/شود/بشود/بشه/ارسال_شود/ارسال_می_شود/فرستاده_شود", m => m.Words("x").Count() <= 4 && !m.Holds("x", "را", "و", "که") ? $"به {m["app"]} {(m.Whole.Contains("ایمیل") ? "ایمیل" : m.Whole.Contains("پیامک") ? "پیامک" : "پیام")} ارسال می‌شود" : null),
        On("یک/یه? پیامک/ایمیل/پیام/اعلان {x}? برای/به {who} هم? می? رود/میرود/برود/ره/میره/بره/شود/بشود/بشه/ارسال_شود/ارسال_می_شود/فرستاده_شود", m => m.Words("x").Count() <= 4 && !m.Holds("x", "را", "و", "که") ? $"به {m["who"]} {(m.Whole.Contains("ایمیل") ? "ایمیل" : m.Whole.Contains("پیامک") ? "پیامک" : "پیام")} ارسال می‌شود" : null),
        // «در صورت رد، بازاریاب درصد را اصلاح می‌کند»: whoever began does it again
        On("^ در_صورت/اگر/چنانچه رد/مخالفت/عدم_تایید شد/شود/کرد/کند? ،? {who} {x} را? اصلاح/ویرایش/تصحیح/بازنگری <do>", m => m.Began("who") && m.Words("x").Count() <= 5 ? $"در صورت رد، برای اصلاح به {m["who"]} برمی‌گردد" : null),
        On("^ در_صورت/اگر/چنانچه رد/مخالفت/عدم_تایید شد/شود/کرد/کند? ،? {j} {x} را? اصلاح/ویرایش/تصحیح/بازنگری <do>", m => (m.Words("j").Count() == 1 && m.Began("j") || m.Opened("j")) && m.Words("x").Count() <= 5 ? $"در صورت رد، برای اصلاح به {m["j"]} برمی‌گردد" : null),
        On("^ در_صورت/اگر/چنانچه رد/مخالفت/عدم_تایید شد/شود/کرد/کند? ،? {app} {x} را? اصلاح/ویرایش/تصحیح/بازنگری <do>", m => m.Words("x").Count() <= 5 ? $"در صورت رد، برای اصلاح به {m["app"]} برمی‌گردد" : null),
        // «سرپرست حادثه‌دیده توضیح می‌دهد»
        On("{who} توضیح/توضیحات خود/خودش/لازم? را? می? دهد/میدهد/بدهد/ده/میده/بده $", m => $"{m["who"]} توضیحات را می‌نویسد"),
        // «در صورت رد، منشی تاریخ دیگری پیشنهاد می‌دهد»: whoever began writes it anew
        On("^ در_صورت/اگر/چنانچه رد/مخالفت/عدم_تایید/نپذیرفت/نپذیرفتن شد/شود/کرد/کند? ،? {who} {x} دیگری/جدیدی/تازه_ای/دیگر_ی را? پیشنهاد/انتخاب/ثبت/وارد/اعلام/پیشنهاد_می می? دهد/میدهد/بدهد/کند/میکند/بکند/کنه/میکنه/ده/میده", m => m.Began("who") && m.Words("x").Count() <= 4 ? $"در صورت رد، برای اصلاح به {m["who"]} برمی‌گردد" : null),
        On("^ در_صورت/اگر/چنانچه رد/مخالفت/عدم_تایید شد/شود/کرد/کند? ،? {app} {x} دیگری/جدیدی/تازه_ای را? پیشنهاد/انتخاب/ثبت/وارد/اعلام می? دهد/میدهد/بدهد/کند/میکند/بکند/کنه/میکنه/ده/میده", m => m.Words("x").Count() <= 4 ? $"در صورت رد، برای اصلاح به {m["app"]} برمی‌گردد" : null),
        // «کارمند علت غیبت را توضیح می‌دهد و مدرک بارگذاری می‌کند»
        On("{who} {x} را توضیح/شرح می? دهد/میدهد/بدهد/ده/میده/بده", m => Explained(m) ? $"{m["who"]} {m["x"]} را می‌نویسد" : null),
        On("{app} {x} را توضیح/شرح می? دهد/میدهد/بدهد/ده/میده/بده", m => Explained(m) ? $"{m["app"]} {m["x"]} را می‌نویسد" : null),
        // «اسم طرف، از کی تا کی و نوع مرخصی»
        On("از کی تا کی", m => m.Sentence("نوشته", "می", "ثبت", "وارد", "مینویسه", "مینویسد", "نویسه", "نویسد", "بنویسه", "بنویسد", "زنه", "میزنه", "فرم") ? m.Before == "و" ? "تاریخ شروع و تاریخ پایان" : "تاریخ شروع، تاریخ پایان" : null),
        // «شکایت‌های با اهمیت زیاد به رئیس شعبه می‌رود و بقیه را معاون شعبه بررسی می‌کند»: by what was entered of them
        On("^ برای? {things} با/دارای {x} {opt} ،? {rest$}", m => m.Words("x").Count() <= 3 && m.Label("opt") is { Length: > 0 } of && m.Words("x").All(w => ComposerText.Words(of).Select(Lexicon.Read).Any(l => ProcessText.SameWord(l, w))) ? $"اگر {of} {m.Option("opt")} باشد، {TheOthers().Replace(m["rest"], ". در غیر این صورت ")}" : null),
        // «اگر ایرادی داشت به کارمند برمی‌گردد. اگر نداشت مدیر مالی امضا می‌کند»: a fault sends it back, so what comes next is of the others
        On("^ <if> {c} داشت/داشته_باشد/داشته_باشه/دارد/داره/بود/باشد/باشه/دید/پیدا_کرد ،? {a$} . <if> {c2}? نداشت/نداشته_باشد/نداشته_باشه/ندارد/نداره/نبود/نباشد/نباشه/ندید/پیدا_نکرد ،? {b$}", m => BackElseOn(m) ? $"{Until(m, "a")}. {m["b"]}" : null),
        On("^ <if> {c} داشت/داشته_باشد/داشته_باشه/دارد/داره/بود/باشد/باشه/دید/پیدا_کرد ،? {a} ، و? <if> {c2}? نداشت/نداشته_باشد/نداشته_باشه/ندارد/نداره/نبود/نباشد/نباشه/ندید/پیدا_نکرد ،? {b$}", m => BackElseOn(m) ? $"{Until(m, "a")}. {m["b"]}" : null),
        On("^ <if> {c} داشت/داشته_باشد/داشته_باشه/دارد/داره/بود/باشد/باشه/دید/پیدا_کرد ،? {a} و <if> {c2}? نداشت/نداشته_باشد/نداشته_باشه/ندارد/نداره/نبود/نباشد/نباشه/ندید/پیدا_نکرد ،? {b$}", m => BackElseOn(m) ? $"{Until(m, "a")}. {m["b"]}" : null),
        // «هم مسئول تدارکات استعلام می‌گیرد و هم کارشناس حقوقی قرارداد را آماده می‌کند»: at the same time
        On("^ {lead} ، هم {who} {a} و هم {who2} {b$}", m => m.Word("lead") is "بعد" or "پس" or "با" or "در" or "وقتی" && m.Words("lead").Count() <= 6 && Done(m, "a") && Done(m, "b") ? $"{m["lead"]}، {m["who"]} {m["a"]} و هم‌زمان {m["who2"]} {m["b"]}" : null),
        On("^ هم {who} {a} و هم {who2} {b$}", m => Done(m, "a") && Done(m, "b") ? $"{m["who"]} {m["a"]} و هم‌زمان {m["who2"]} {m["b"]}" : null),
        // «اگر قیمت بیش از ۱۰ درصد افزایش داشته باشد»: by how much it rose, no price of ten hundredths
        On("^ <if> {x} <over> {num} درصد? افزایش/کاهش/رشد/تغییر/تفاوت/اختلاف داشته_باشد/داشته_باشه/داشت/دارد/یابد/بیابد/یافت/یافته_باشد/پیدا_کند/پیدا_کرد/کند/کرد/بکند/کرده_باشد ،?", Rose),
        On("^ <if> {x} <over> {num} درصد? گران_تر/گرانتر/بیشتر/ارزان_تر/ارزانتر/کمتر شد/شود/شده_باشد/بشود/بشه/باشد/باشه/بود ،?", Rose),
        // «… به کارمند خبر بده و تمام شود»: said as an order
        On("به {app} خبر/اطلاع بده/بدید/بدین/بدهید/دهید/بدهند/بدن/بدهد ،? و پرونده/درخواست/کار/فرایند? تمام/تموم/بسته/مختومه/خاتمه می? شود/بشود/شه/بشه/میشود/میشه/یابد/پیدا_کند", m => $"به {m["app"]} اطلاع داده و پرونده بسته می‌شود"),
        // «رئیس شعبه نظر می‌دهد، بعد رئیس شعبه مقصد. اگر هر کدام مخالفت کردند … تمام شود»: an opinion that decides is an approval
        On("^ {x} نظر می? دهد/دهند/ده/دن/میدهد/میدهند/میده/میدن/بدهد/بدهند/بده/بدن . <if> {z}? مخالف بود/باشد/باشه/بودند/باشند/بودن/باشن ،? {rest$}", Opposed),
        On("^ {x} نظر می? دهد/دهند/ده/دن/میدهد/میدهند/میده/میدن/بدهد/بدهند/بده/بدن . <if> {z}? مخالفت کرد/کردند/کند/کنند/کردن/کنن/کنه/داشت/داشتند/داشتن/داشته_باشند ،? {rest$}", Opposed),
        On("^ {x} نظر می? دهد/دهند/ده/دن/میدهد/میدهند/میده/میدن/بدهد/بدهند/بده/بدن ،? و? {y$} . <if> {z}? مخالف بود/باشد/باشه/بودند/باشند/بودن/باشن ،? {rest$}", Opposed),
        On("^ {x} نظر می? دهد/دهند/ده/دن/میدهد/میدهند/میده/میدن/بدهد/بدهند/بده/بدن ،? و? {y$} . <if> {z}? مخالفت کرد/کردند/کند/کنند/کردن/کنن/کنه/داشت/داشتند/داشتن/داشته_باشند ،? {rest$}", Opposed),
        // «سه نفر رأی می‌دهند. اگر حداقل دو نفر موافق بودند …»: how many of them it takes is a rule of the vote
        On("^ <if> {x} موافق/موافقت بودند/باشند/بود/باشد/بودن/باشن/کردند/کنند/داشتند ،? {rest$}", m => m.Words("x").Count() <= 6 && m.Holds("x", "نفر", "نفرشان", "عضو", "اعضا", "رای", "اکثریت", "بیشتر", "بیشترشان", "نصف", "نیمی") && !m.Holds("x", "هر", "همه") && (m.ApprovedBefore || m.VotedBefore) ? Voted(m) : null),
        // «اگر کارمند مدیر واحد باشد تأیید مدیر مستقیم لازم نیست و مستقیم به مدیر مالی می‌رود. در غیر این صورت …»: what is not needed is said by the other way
        On("^ <if> {cond} <is> ،? {ok} {who} لازم/ضروری/الزامی/نیاز نیست/ندارد و {rest$} . <else> {other$}", m => m.Words("cond").Count() <= 9 && m.Holds("other", m.Words("who").First()) ? $"اگر {m["cond"]} باشد {Bare(m["rest"])}. در غیر این صورت {m["other"]}" : null),
        On("^ <if> {cond} <is> ،? نیازی/نیاز به {ok} {who} نیست/ندارد و {rest$} . <else> {other$}", m => m.Words("cond").Count() <= 9 && m.Holds("other", m.Words("who").First()) ? $"اگر {m["cond"]} باشد {Bare(m["rest"])}. در غیر این صورت {m["other"]}" : null),
        // «در صورت نبود بودجه، … . در صورت وجود بودجه، …»
        On("^ در_صورت نبود/نبودن/عدم_وجود/فقدان {x} ، {rest$}", m => There(m) ? $"اگر {m["x"]} موجود نبود، {m["rest"]}" : null),
        On("^ در_صورت وجود/بودن {x} ، {rest$}", m => There(m) ? $"اگر {m["x"]} موجود بود، {m["rest"]}" : null),
        // «درخواست را بررسی و در صورت موافقت امضا می‌کند»
        On("{who} {x} را? بررسی/کنترل/مطالعه و در_صورت موافقت/تایید/صحت/صلاحدید {y}? امضا/تایید/تصویب <do>", m => m.Words("x").Count() <= 6 && m.Words("y").Count() <= 3 && !m.Holds("x", "و", "که", "اگر") ? $"{m["who"]} {m["x"]} را بررسی و تأیید می‌کند" : null),
        // «آن را برای کارمند پس می‌فرستد»
        On("را? برای/به {app} پس می? فرستد/میفرستد/بفرستد/فرسته/میفرسته/بفرسته/دهد/میدهد/بدهد/ده/میده/بده", m => $"را به {m["app"]} برمی‌گرداند"),
        // «سالم بودن آن را ثبت می‌کند»: whether it is so
        On("{s} بودن/نبودن ان/انها/ان_ها را ثبت/وارد/مشخص/اعلام/تعیین <do>", m => m.Words("s").Count() == 1 && (Lexicon.State(m.Word("s")) || m.Word("s") is "موجود") ? $"مشخص می‌کند که {m["s"]} است یا نه" : null),
        // «تا وقتی تأیید نکرده هر روز به او یادآوری شود»: again and again, until it is done
        On("^ تا/مادامی وقتی/زمانی/موقعی/هنگامی? که? {x}? نکرده/نداده/نشده/نکند/ندهد/نشود/نکرد/نداد/نشد است? ،? {rest$}", m => m.Words("x").Count() <= 6 && m.Holds("rest", "یاداوری", "هشدار", "تذکر") && m.Holds("rest", "هر", "روزانه", "روزی", "مرتب", "مرتبا", "مدام", "هفتگی") ? m["rest"] : null),
        // «اگر تا سه روز انجام نشد به مدیر مالی اطلاع داده شود و اگر تا پنج روز انجام نشد به مدیر امور شعب»: the same is done for them
        On("به {who} {v} و <if> تا/ظرف/طی {dur} {x}? انجام/پاسخ/تایید/اقدام/جواب نشد/نکرد/نداد/نشود/نکند/ندهد/نشده_بود ،? به {who2} $", m => m.Words("v").ToList() is { Count: >= 2 and <= 4 } v && (Lexicon.Inform.Contains(v[0]) || v[0] is "ارجاع" or "هشدار" or "یاداوری" or "خبر" or "سپرده" or "واگذار") && m.Words("x").Count() <= 3
            ? $"به {m["who"]} {m["v"]} و اگر تا {m["dur"]} {m["x"]} انجام نشد به {m["who2"]} {m["v"]}" : null),
        // «مدیر مالی بررسی می‌کند و اگر موافق بود تأیید می‌کند وگرنه دلیلش را می‌نویسد»، «اگر موافقت کرد تأیید و در غیر این صورت رد می‌کند»: that is what approving is, and what comes of a refusal
        .. from look in new[] { "", "{z} <do> ،? و ", "{z} <do> . ", "{s}? می? بیند/میبیند/ببیند/ببینه/میبینه/خواند/میخواند/بخواند/میخونه/بخونه ،? و " }
           from agrees in new[] { "{x} بداند/بدونه/دانست/ببیند/ببینه/دید/تشخیص_دهد/تشخیص_بدهد/تشخیص_داد/بود/باشد/باشه", "موافقت/قبول <did>", "موافقت/رضایت داشت/داشته_باشد/داشته_باشه/دارد/داره" }
           from not in new[] { "<else>", "<if> نه/نبود/نباشد/ندانست/نباشه/نکرد/نکند/نکنه/نداشت" }
           select On($"^ {{who}} {look}<if> {agrees} ،? {{ok}} <do>? ،? و? {not} ،? {{rest$}}", Agrees),
        // «مدیر مالی اگر موافق بود تأیید می‌کند و اگر نبود … برمی‌گرداند»: that is what approving is
        On("^ {who} <if> موافق/راضی <is> ،? {ok} <do> و <if> نبود/نباشد/نباشه/نبودند/نباشند {rest$}", m => m.Approves("who") ? null : $"{m["who"]} تأیید می‌کند و اگر رد کرد {m["rest"]}"),
        On("^ {who} <if> موافق/راضی <is> ،? {ok} <do>", m => m.Approves("who") ? null : $"{m["who"]} تأیید می‌کند"),
        // «اگر هم مبلغ بیشتر از ۱۰ میلیون باشد هم فوری باشد»
        On("^ <if> هم {x} <is> ،? و? هم {y} <is>", m => m.Words("x").Count() <= 9 && m.Words("y").Count() <= 9 && !m.Holds("x", "یا", "اگر") && !m.Holds("y", "یا", "اگر") ? $"اگر {m["x"]} و {m["y"]} باشد" : null),
        // «خریدهای خدمت و خریدهای فوری را مدیر مالی هم تأیید می‌کند»: these and those — «خریدهای خدمت و فوری» are both at once
        On("^ برای? {things} {opt} و {things2} {opt2} را? ،? {who} {rest$}", m => OfTwo(m, "یا")),
        On("^ برای? {things} {opt} یا {things2}? {opt2} را? ،? {who} {rest$}", m => OfTwo(m, "یا")),
        On("^ برای? {things} {opt} و {opt2} را? ،? {who} {rest$}", m => OfTwo(m, "و")),
        // «حداقل سه پیش‌فاکتور بگیرد و بارگذاری کند و فروشنده پیشنهادی را مشخص کند»: what is got is what is handed in
        On("^ {who} {x} می? گیرد/میگیرد/بگیرد/گیره/میگیره/بگیره و بارگذاری/پیوست/ضمیمه <do> و {rest$}", m => m.Words("x").Count() <= 5 && !m.Holds("x", "از", "با", "و", "را", "به") ? $"{m["who"]} {Counted(m["x"])} را بارگذاری می‌کند و {m["rest"]}" : null),
        On("^ {who} از {y} {x} می? گیرد/میگیرد/بگیرد/گیره/میگیره/بگیره و بارگذاری/پیوست/ضمیمه <do> {rest$}?", m => m.Words("y").Count() <= 3 && m.Words("x").Count() <= 3 && m.Named("x") is null && Lexicon.IsData([.. m.Words("x").Select(Lexicon.Read)]) && !m.Holds("y", "را", "و", "که") ? $"{m["who"]} {m["x"]} را بارگذاری می‌کند{(m.Has("rest") ? " " + m["rest"] : "")}" : null),
        // «… ثبت می‌کند و به خودش و جانشینش خبر می‌دهد»: whoever asked, and the other
        On("به خود/او/وی/ایشان و به? {who2}", m => m.Sentence("خبر", "اطلاع", "پیامک", "ایمیل", "اعلام", "مطلع") ? $"به متقاضی و {m["who2"]}" : null),
        // «از چه تاریخی تا چه تاریخی و جانشینش رو می‌نویسه»
        On("از چه/کدام تاریخی/روزی تا چه/کدام تاریخی/روزی", m => m.Before == "و" ? "تاریخ شروع و تاریخ پایان" : "تاریخ شروع، تاریخ پایان"),
        On("از چه/کدام ساعتی/زمانی تا چه/کدام ساعتی/زمانی", m => m.Before == "و" ? "ساعت شروع و ساعت پایان" : "ساعت شروع، ساعت پایان"),
        // «اگر لازم نداشت به همکار اطلاع داده شود و تمام»
        On("و تمام/تمومه/تمامه/تموم/والسلام $", _ => "و فرایند تمام می‌شود"),
        // «مدیر واحد از کیفیت کار شرکت امتیاز می‌ده، از ۱ تا ۱۰»: a mark of it is written down
        On("{who} از {x} امتیاز/نمره می? دهد/میدهد/بدهد/ده/میده/بده/دهند/میدهند/بدهند ،? از/بین? {num} تا/الی {num2} $", m => Scored(m, $" ({m["num"]} تا {m["num2"]})")),
        On("{who} از {x} امتیاز/نمره می? دهد/میدهد/بدهد/ده/میده/بده/دهند/میدهند/بدهند $", m => Scored(m, "")),
        // «گزارش‌دهنده صحت عملکرد دستگاه را تأیید و پرونده بسته شود»: they do the one, the other comes of it
        On("را {ok} و پرونده/درخواست/کار/فرایند/موضوع/گزارش بسته/مختومه/تمام <done> $", m => $"را {m["ok"]} می‌کند و پرونده بسته می‌شود"),
        // «یک نسخه به منابع انسانی می‌رود»، «رونوشت آن به حراست ارسال می‌شود»: they are told, nothing is asked of them (an archive keeps it)
        On("یک? نسخه/رونوشت/رونوشتی/کپی ای/یی? از? ان/رای/حکم/نامه/ابلاغ/گزارش? هم/نیز? به/برای {who} هم/نیز? ارسال/فرستاده/داده/تحویل? داده? می? رود/میرود/شود/میشود/بشود/برود/گردد/میگردد/میره/میشه", m => m.Holds("who", "بایگانی", "ارشیو", "دبیرخانه", "اسناد") ? null : $"به {m["who"]} اطلاع داده می‌شود"),
        // «حکم صادر و به کارمند و مدیر او اطلاع داده می‌شود»: it is issued by somebody first
        On("^ {x} صادر/تهیه/اماده/چاپ/تنظیم/تدوین و به/برای {y} اطلاع/خبر داده می? شود/میشود/بشود/گردد/میگردد/شه/میشه", m => m.Words("x").Count() <= 5 && m.Named("x") is null && !m.Holds("x", "را", "و", "توسط") ? $"{m["x"]} {m.Word1} می‌شود و به {m["y"]} اطلاع داده می‌شود" : null),
        On("^ {x} صادر/تهیه/اماده/چاپ/تنظیم/تدوین و به/برای {y} ارسال/ابلاغ/اعلام/پیامک/ایمیل/تحویل داده? می? شود/میشود/بشود/گردد/میگردد/شه/میشه", m => m.Words("x").Count() <= 5 && m.Named("x") is null && !m.Holds("x", "را", "و", "توسط") ? $"{m["x"]} {m.Word1} می‌شود. {m["x"]} به {m["y"]} ابلاغ می‌شود" : null),
        // «عملکرد او را با نمره ۱ تا ۱۰ ارزیابی می‌کند»
        On("{who} {x} را با? نمره/امتیاز از? {num} تا {num2} ارزیابی/بررسی/داوری/سنجش <do>", m => m.Words("x").Count() <= 6 ? $"{m["who"]} {m["x"]} را ارزیابی می‌کند و نمره ({m["num"]} تا {m["num2"]}) را ثبت می‌کند" : null),
    ];

    /// <summary>What is said to happen when the time is over: somebody is told, or gets the work («کار به مدیر فناوری اطلاعات می‌رود»); null when it is something else.</summary>
    private static string? PastDue(Said m)
    {
        if (m.Holds("to", "اگر", "وگرنه")) return null;
        var w = m.Words("to").ToList();
        // («… وگرنه درخواست خودکار رد می‌شود»، «… به مرحله بعد می‌رود»: what the case does then)
        if (Itself(w)) return m["to"];
        if (w.Count > 3 && !w.Any(x => Lexicon.Inform.Contains(x) || Lexicon.Remind.Contains(x) || x is "گزارش" or "هشدار" or "تذکر") && w[0] is "کار" or "پرونده" or "درخواست" or "موضوع" && w[1] is "به" or "برای" or "پیش" or "نزد" && w[^1] is "رود" or "میرود" or "برود" or "بره" or "میره" or "شود" or "میشود" or "بشود" or "یابد"
            && m.Lead("to", x => x is "رود" or "میرود" or "برود" or "بره" or "میره" or "می" or "شود" or "میشود" or "بشود" or "سپرده" or "داده" or "منتقل" or "ارجاع" or "واگذار" or "محول" or "انتقال" or "یابد" or "ارسال" or "فرستاده") is { Length: > 0 } whom && whom.IndexOf(' ') is > 0 and var space)
            return $"{whom[(space + 1)..].Trim()} ارجاع می‌شود";
        return w.Count <= (w.Any(x => x is "دیگر" or "دیگه" or "بعد" or "پس") ? 30 : 16) && w.Any(x => Lexicon.Inform.Contains(x) || Lexicon.Remind.Contains(x) || x is "ارجاع" or "هشدار" or "تذکر" or "گزارش") ? m["to"] : null;
    }

    /// <summary>What a case does with nobody: it is refused, called off, or goes on.</summary>
    private static bool Itself(List<string> w) => w.Count is >= 2 and <= 12 && w[^1] is "شود" or "میشود" or "بشود" or "گردد" or "میگردد" or "شه" or "میشه" or "بشه" or "رود" or "میرود" or "برود" or "بره" or "میره" or "یابد" or "مییابد" && !w.Any(Lexicon.Negative.Contains) && !w.Contains("نمی")
        && (w.Any(x => x is "رد" or "لغو" or "بسته" or "منتفی" or "باطل" or "مختومه" or "حذف" or "کنسل" or "منقضی") && !w.Any(x => x is "را" or "توسط") || w.Contains("بعد") && w.Any(x => x is "مرحله" or "گام") || w.Contains("ادامه") || w.Any(x => x is "تلقی" or "محسوب" or "خودکار") && w.Any(Lexicon.Approve.Contains));

    /// <summary>By how much something rose or fell, compared: «افزایش قیمت بیشتر از ۱۰ درصد باشد»; null where no percentage is said.</summary>
    private static string? Rose(Said m)
    {
        if (!m.Holds0("درصد") || m.Words("x").Count() is 0 or > 4 || m.Holds("x", "اگر", "که", "را", "از")) return null;
        var how = m.Holds0("کاهش", "ارزان", "ارزانتر", "کمتر") ? "کاهش" : m.Holds0("تفاوت", "اختلاف") ? "تفاوت" : m.Holds0("تغییر") ? "تغییر" : "افزایش";
        return $"اگر {how} {m["x"]} بیشتر از {m["num"].Replace("درصد", "", StringComparison.Ordinal).Trim()} درصد باشد، ";
    }

    /// <summary>What whoever gives an opinion decides: against it, and the case is refused. Whoever comes after them («بعد رئیس شعبه مقصد») does the same.</summary>
    private static string? Opposed(Said m)
    {
        if (m.Words("z").Count() > 5 || m.Holds("x", "اگر", "که", "را") || m.Words("x").Count() > 12 || m.Holds("rest", "اگر") && m.Word("rest") == "و") return null;
        // («…، بعدش رئیس شعبه مقصد»: only who comes next)
        if (m.Has("y") && (m.Words("y").Count() > 7 || m.Words("y").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)))) return null;
        var several = m.Has("y") || m.Holds("z", "کدام", "یکی", "هرکدام", "یک", "هریک", "یکیشان") || m.Holds("x", "و");
        return $"{m["x"]} تأیید می‌کند{(m.Has("y") ? $" و {m["y"].TrimStart('و', ' ', '،')}" : "")}. اگر {(several ? "یکی از آن‌ها رد کرد" : "رد کرد")}، {m["rest"]}";
    }

    /// <summary>A fault that sends the case back or ends it, then the case without one.</summary>
    private static bool BackElseOn(Said m) => m.Words("c").ToList() is { Count: <= 5 } c && c.Any(Lexicon.Findings.Contains) && (!m.Has("c2") || m.Words("c2").ToList() is { Count: <= 4 } other && other.Any(Lexicon.Findings.Contains))
        && m.Words("a").ToList() is { Count: <= 16 } a && !a.Contains("اگر") && a.Any(w => Lexicon.Return.Contains(w) || Lexicon.Refusal.Contains(w) || w.Contains("گردان", StringComparison.Ordinal) || w is "برمی" or "پس" or "بسته") && !m.Holds("b", "اگر", "وگرنه");

    /// <summary>What is said from the beginning of the match up to the end of one of its parts.</summary>
    private static string Until(Said m, string part) => m.Whole[..(m.Whole.IndexOf(m[part], StringComparison.Ordinal) + m[part].Length)].TrimEnd(' ', '.', '،');

    /// <summary>A part that says what somebody does, with its verb.</summary>
    private static bool Done(Said m, string part) => m.Words(part).ToList() is { Count: > 1 and <= 16 } w && (Lexicon.Finite.Contains(w[^1]) || Lexicon.JoinedVerb(w[^1])) && !w.Contains("هم");

    /// <summary>What a vote asks for: approved when it is reached; how many it takes is set in the designer.</summary>
    private static string Voted(Said m)
    {
        m.Note($"شرح می‌گوید «{m["x"]} موافق»؛ در این طرح تأیید همان یک نفر یا گروه کافی است. برای این‌که چند نفر رأی بدهند و با چند رأی تأیید شود، در طراح فرایند «رأی‌گیری» آن مرحله را تنظیم کنید.");
        return $"در صورت تأیید، {m["rest"]}";
    }

    /// <summary>Something is there or not («بودجه»، «ظرفیت»): no fault that is found.</summary>
    private static bool There(Said m) => m.Words("x").Count() is >= 1 and <= 4 && !m.Words("x").Any(w => Lexicon.Findings.Contains(w) || Lexicon.Flaws.Contains(w) || Lexicon.Refusal.Contains(w) || w is "که" or "را" or "مشکل" or "تایید" or "و" or "یا") && m.Named("x") is null or { Guess: true };

    /// <summary>Cases told by a choice of one information and a choice of another.</summary>
    private static string? OfTwo(Said m, string joined) => m.Label("opt") is { Length: > 0 } one && m.Label("opt2") is { Length: > 0 } other && one != other && !m.Holds("rest", "بقیه", "برای", "مابقی", "سایر")
        ? $"اگر {one} {m.Option("opt")} باشد {joined} {other} {m.Option("opt2")} باشد، {m["who"]} {m["rest"]}" : null;

    /// <summary>«… و بقیه را»: what is done with the others.</summary>
    [GeneratedRegex(@"\s*(?:،|و|ولی|اما)\s+(?:بقیه|سایرین|سایر|مابقی|باقی)(?:ٔ|[\u200c\s]?ی)?(?:\s+(?:موارد|\p{L}+[\u200c]?ها(?:ی)?))?(?:\s+(?:را|رو))?\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TheOthers();

    /// <summary>Two comparisons in one condition, each with a verb of its own («… خدمات باشد یا مبلغ بیشتر از … باشد»).</summary>
    private static bool TwoOf(Said m) => m.Named("y") is null && !m.Holds("x", "اگر", "باشد", "بود", "یا", "و") && !m.Holds("y", "اگر", "باشد", "بود") && m.Words("y").Any(w => w is "از" or "بالای" or "زیر" or "حداقل" or "حداکثر" or "تا");

    /// <summary>The mark somebody gives to something, as what they write down.</summary>
    private static string? Scored(Said m, string span) => m.Words("x").Count() <= 5 && m.Named("x") is null or { Guess: true } && !m.Holds("x", "را", "که", "و", "از", "تا", "اگر")
        ? $"{m["who"]} {(m.Whole.Contains("نمره", StringComparison.Ordinal) ? "نمره" : "امتیاز")} {m["x"]}{span} را ثبت می‌کند" : null;

    private static string? Chosen(Said m, string rest)
    {
        if (m.Words("o").Count() > 6 || m.Holds("o", "توسط", "را", "به", "که", "اگر")) return null;
        var whole = m.Whole;
        var who = new[] { "پیمانکار", "فروشنده", "تأمین‌کننده", "تامین‌کننده", "مجری", "برنده", "مشاور" }.FirstOrDefault(w => whole.Contains(w, StringComparison.Ordinal)) ?? "تأمین‌کننده";
        return $"{(m.Has("o") ? m["o"] + (m.Words("o").Count() > 2 ? "، " : " ") : "")}یکی {who} را انتخاب می‌کند{rest}";
    }

    private static string? Two(Said m, string than) =>
        m.Words("l").Count() <= 4 && m.Named("l") is null or { Guess: true } && Lexicon.IsData([.. m.Words("l").Select(Lexicon.Read)]) && !m.Holds("l", "اگر", "برای", "که", "را") ? $"اگر {m["l"]} {than} {m["num"]} باشد به {m["b"]}. در غیر این صورت {m["c"]}" : null;

    /// <summary>Things only, with no verb and nobody among them.</summary>
    private static bool Nouns(Said m, string of) => m.Words(of).Count() is >= 1 and <= 14 && m.Named(of) is null or { Guess: true } && !m.Holds(of, "را", "رو", "که", "اگر", "می", "به", "شود", "کند", "است");

    /// <summary>What somebody explains is written down («علت غیبت»، «دلایل تأخیر»).</summary>
    private static bool Explained(Said m) => m.Words("x").Count() is >= 1 and <= 5 && m.Word("x") is "علت" or "دلیل" or "دلایل" or "علل" or "ماجرا" or "شرح" or "نحوه" or "چگونگی" && !m.Holds("x", "را", "که", "به");

    /// <summary>A list of what is entered: information by its words, or several things.</summary>
    private static bool Fielded(Said m) => m.Words("x").Count() is >= 1 and <= 40 && !m.Holds("x", "را", "که", "اگر", "می") && m.Named("x") is null or { Guess: true } && (Lexicon.IsData([.. m["x"].Split('،', ',')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).SelectMany(ComposerText.Words).Select(Lexicon.Read)]) || m["x"].Contains('،'));

    // ================================================================== whose a stage is

    /// <summary>«مرحله ۲ (کارشناس منابع انسانی): بررسی و صدور گواهی»: whoever does it, before its work («مرحله ۲: کارشناس منابع انسانی: …»).</summary>
    private string? Whose()
    {
        StringBuilder? sb = null;
        var done = 0;
        for (var i = 2; i < Count; i++)
        {
            if (!_text.Tokens[i].Opens || _text.StageAt(i - 2) is not { Length: 2 } || !_text.Tokens[i - 2].Line && i > 2) continue;
            var to = i;
            while (to < Count && _text.Tokens[to].InParens) to++;
            if (to >= Count || !_text.Tokens[to].Colon || (Someone(i) is { } who ? who : _text.Starts(i, Lexicon.Applicants) is > 0 and var n ? i + n : -1) != to) continue;
            var closes = _text.Source.IndexOf(':', _text.Tokens[to - 1].End);
            (sb ??= new()).Append(_text.Source.AsSpan(done, _text.Tokens[i - 1].End - done)).Append(": ").Append(_text.Raw(i, to - 1)).Append(':');
            done = closes + 1;
        }
        return sb?.Append(_text.Source.AsSpan(done)).ToString();
    }

    // ================================================================== a form said of itself

    /// <summary>What closes the list of what a form holds («… را داشته باشد»، «… پرسیده شود»).</summary>
    private static readonly HashSet<string> Holding = Lexicon.Set("داشته باشد باشه باشند دارد داره دارند است هست هستند بگیرد بگیره گیرد میگیرد بپرسد بپرسه پرسد میپرسد بخواهد بخواد خواهد پرسیده خواسته گرفته وارد نوشته ثبت پر تکمیل درج آورده بیاید بیاد شود بشود بشه میشود میشه شوند می را رو هم نیز لازم");
    /// <summary>What stands between a form's name and what it holds.</summary>
    private static readonly HashSet<string> Opening = Lexicon.Set("باید شامل دارای حاوی مشتمل متشکل بر از این فیلد فیلدها فیلدهای ها های موارد اطلاعات ستون ستونها ستونهای اقلام زیر ذیل را رو هم نیز داشته باشد باشه باشند دارد داره دارند است هست هستند عبارتند عبارت اند شود میشود می بگیرد بپرسد بیاید لازم مورد نیاز به شرح");

    /// <summary>
    /// «فرم شروع این فیلدها را داشته باشد: نام کالا، …»، «فیلدهای فرم درخواست: …»، «فرم مرحلهٔ دوم نظر و تاریخ بررسی داشته باشد»: what a form holds, said of the form and not of
    /// whoever fills it. Where nobody began yet it is what whoever starts enters; else it is of the step before it, or of the stage it names.
    /// </summary>
    private string? Formed()
    {
        var edits = new List<(int From, int To, string Text)>();
        var began = false;
        Clause? start = null;
        for (var at = 0; at < Count && _text.PartOf(at) == 0; at = _ends[at])
        {
            var end = _ends[at];
            // («فیلدها: …» under «مرحله ۱»: a line of its stage)
            if (_text.Clauses.Any(c => c.Key is not null && c.Sentence == _text.SentenceOf(at) && (c.Stage > 0 || began)) || Held(After(at), end) is not { } held)
            {
                // («ثبت درخواست تعمیر توسط کارمند.»: begun too, without a verb)
                start ??= _text.Clauses.FirstOrDefault(c => (c.HasVerb || c.At.Any(i => Word(i) == "توسط")) && c.At.Count > 1 && c.At[0] >= at && c.At[^1] < end && Doers(c).Count > 0);
                began |= start is not null;
                continue;
            }
            var to = held.To < Count && _text.Tokens[held.To - 1].InParens && _text.Tokens[held.To - 1].End < _text.Source.Length && _text.Source[_text.Tokens[held.To - 1].End] is ')' or ']' ? _text.Tokens[held.To - 1].End + 1 : _text.Tokens[held.To - 1].End;
            if (held.To == Count && _text.Tokens[held.To - 1].InParens) to = _text.Source.IndexOf(')', _text.Tokens[held.To - 1].End) is >= 0 and var closes ? closes + 1 : to;
            var list = _text.Source[_text.Tokens[held.From].Start..to].Trim(' ', '،', ':');
            var ends = Math.Max(to, _text.Tokens[end - 1].End);
            // («فرم مرحلهٔ دوم …» said elsewhere: it goes to that stage)
            if (held.Stage is { } stage && _text.Clauses.LastOrDefault(c => c.Stage == stage && c.At.Count > 0 && !(c.At[0] >= at && c.At[0] < end)) is { } last && _text.ClauseAt(at).Stage != stage && last.At[^1] < at)
            {
                var into = _text.Tokens[last.At[^1]].End;
                edits.Add((into, into, $". فیلدهای فرم: {list}"));
                edits.Add((_text.Tokens[at].Start, ends, ""));
                continue;
            }
            // «فرم درخواست شامل … است. کارمند فرم را پر می‌کند و …»: it is said next who fills it
            if (!began && Filled(end) is { } filled)
            {
                edits.Add((_text.Tokens[at].Start, ends, ""));
                edits.Add((_text.Tokens[filled.From].Start, _text.Tokens[filled.To].End, list));
                began = true;
                continue;
            }
            // («… . فرم شروع این فیلدها را داشته باشد: …» at the end of the text: it goes to where the case begins)
            if (start is { At: [.., var starts] } && _text.SentenceOf(at) - _text.SentenceOf(starts) > 1 && Enumerable.Range(at, Math.Min(6, end - at)).Any(i => Word(i) is "فرم" && Word(i + 1) == "شروع"))
            {
                var into = _text.Tokens[starts].End;
                while (into < _text.Source.Length && _text.Source[into] is ')' or '.') into++;
                edits.Add((into, into, $". فیلدهای فرم: {list}. "));
                edits.Add((_text.Tokens[at].Start, ends, ""));
                continue;
            }
            edits.Add((_text.Tokens[After(at)].Start, ends, began ? $"فیلدهای فرم: {list}" : $"متقاضی {list} را وارد می‌کند"));
            began = true;
        }
        if (edits.Count == 0) return null;
        var sb = new StringBuilder();
        var done = 0;
        foreach (var (from, to, text) in edits.OrderBy(e => e.From))
        {
            if (from < done) continue;
            sb.Append(_text.Source.AsSpan(done, from - done)).Append(text);
            done = to;
            while (text.Length == 0 && done < _text.Source.Length && _text.Source[done] is '.' or ' ') done++;
        }
        return sb.Append(_text.Source.AsSpan(done)).ToString().Trim();
    }

    /// <summary>The words for the form where somebody fills it, in one of the next sentences («کارمند | فرم درخواست | را پر می‌کند»).</summary>
    private (int From, int To)? Filled(int after)
    {
        foreach (var c in _text.Clauses.Where(c => c is { Part: 0, HasVerb: true, IsCondition: false } && c.At.Count is > 2 and <= 12 && c.At[0] >= after).Take(2))
            if (c.At.FindIndex(i => Word(i) is "فرم") is >= 0 and var f && c.At.FindIndex(f, i => Word(i) is "را" or "رو") is var ra && ra > f && ra - f <= 4 && c.At.Skip(ra + 1).Any(i => Word(i) is "پر" or "تکمیل" or "ثبت" or "ارسال" or "وارد" or "فرستد" or "میفرستد") && Doers(c).Count > 0
                && !Enumerable.Range(f + 1, ra - f - 1).Any(k => Pause(c.At[k]) || Word(c.At[k]) is "و" or "با" or "شامل"))
                return (c.At[f], c.At[ra - 1]);
        return null;
    }

    /// <summary>The list of what a form holds in a sentence that says so of the form, and the stage it names; null for any other sentence.</summary>
    private (int From, int To, int? Stage)? Held(int at, int end)
    {
        var k = at;
        var inside = Word(k) is "در" or "داخل" or "توی";
        if (inside) k++;
        if (Word(k) is "این" or "همین" or "ان" or "یک") k++;
        var fields = Word(k) is "فیلدها" or "فیلدهای" ? 1 : Word(k) == "فیلد" && Word(k + 1) is "ها" or "های" ? 2 : 0;
        if (fields > 0) k += fields;
        var form = Word(k) is "فرم" or "فرمی" or "برگه" or "کاربرگ";
        if (form) k++;
        if (!form && fields == 0 || k >= end) return null;
        // the form's name, up to what opens its list
        var named = k;
        var colon = Enumerable.Range(k, end - k).FirstOrDefault(i => _text.Tokens[i].Colon && !_text.Tokens[i].InParens, -1);
        var stop = colon > 0 ? colon : end;
        // «فرم این مرحله …»
        if (Word(k) is "این" or "همین" or "ان" && Word(k + 1) is "مرحله" or "گام" or "قسمت" or "بخش" or "کار") k += 2;
        // («فرم | نام کارمند، نام دوره و هزینه دارد»، «فرم درخواست | نام کالا …»)
        while (k < stop && !Opening.Contains(Word(k)) && k - named < 7 && !(colon < 0 && Lexicon.Data.Contains(Word(k)) && !_text.Tokens[k].Quoted && !_text.Joined(k) && !(k == named && Lexicon.Things.Contains(Word(k))))) k++;
        int? stage = Enumerable.Range(named, Math.Max(0, k - named)).Select(i => _text.StageAt(i)).FirstOrDefault(s => s is not null)?.Stage;
        // («فرم درخواست را مدیر مالی امضا می‌کند»: something is done with it)
        // («فرم دوم، «قرارداد»، مال کارشناس حقوقی است و …»: somebody's)
        if (Enumerable.Range(named, k - named).Any(i => Word(i) is "که" or "توسط" or "به" or "مال" or "برای" or "جداگانه" || i > named && Pause(i) || Lexicon.Finite.Contains(Word(i)) || Lexicon.Continuous.Contains(Word(i)) || Someone(i) is not null)) return null;
        // («برگهٔ تسویه صادر و شمارهٔ آن ثبت می‌شود»: it is made, nothing is said of what it holds)
        if (Enumerable.Range(named, k - named).Any(i => (Lexicon.Work.Contains(Word(i)) || Lexicon.WorkToo.Contains(Word(i)) || Lexicon.Approve.Contains(Word(i)) || Word(i) is "صادر" or "امضا" or "چاپ" or "بایگانی") && Word(i + 1) is "و" or "می" or "شود" or "میشود" or "شد" or "شده" or "بشود")) return null;
        var from = k;
        while (from < stop && Opening.Contains(Word(from))) from++;
        if (colon > 0)
        {
            if (from < colon) return null;
            from = colon;
        }
        else if (from == k && (from >= end || !Lexicon.Data.Contains(Word(from)))) return null;
        var to = end;
        while (to > from && Holding.Contains(Word(to - 1)) && !_text.Tokens[to - 1].InParens) to--;
        // it says that the form holds them («… داشته باشد»، «شامل …»)، or they stand after a colon
        if (from >= to || colon < 0 && to == end && !Enumerable.Range(k, from - k).Any(i => Word(i) is "شامل" or "دارای" or "حاوی" or "مشتمل" or "متشکل") || colon < 0 && to < end && !inside && Enumerable.Range(to, end - to).All(i => Word(i) is "است" or "هست" or "باشد" or "باشه" or "باشند" or "هستند") && k == from) return null;
        var list = Enumerable.Range(from, to - from).ToList();
        if (list.Any(i => !_text.Tokens[i].InParens && Word(i) is "را" or "رو" or "اگر" or "که" or "توسط" or "می" or "مال") || Someone(from) is { } who && !(Named(from, who) is { Guess: true } || Lexicon.Data.Contains(Word(from)))) return null;
        // («فرم باید جمع کل را هم داشته باشد»: whatever it is called)
        return LabelReader.Items(_text, list) is { Count: > 0 } labels && (labels.Count > 1 || ComposerText.Words(labels[0].Label).Select(Lexicon.Read).ToArray() is var only && (Lexicon.IsData(only)
            || only.Length <= 4 && Enumerable.Range(k, from - k).Any(i => Word(i) is "باید") && only[0] is not ("مهلت" or "ایراد" or "اشکال" or "نقص" or "مشکل" or "نیاز" or "نیازی" or "اعتبار" or "خطا"))) ? (from, to, stage) : null;
    }
}
