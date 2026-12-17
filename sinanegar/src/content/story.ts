import type { Lang } from "@/lib/i18n";

/**
 * The publisher's own words. The Persian texts are the owner's, verbatim (only cut into pages at sentence ends);
 * the English is a faithful translation. Nothing here may be embellished: no claim is added that the owner did
 * not write. Captions of the photographs are in src/content/photos.ts.
 */
export type StoryPage = { head: string; text: string[]; list?: string[]; photo: string };

type Story = {
  name: string;
  /** the three typed lines of the opening; `accent` is typed with the orange half of the ribbon */
  slogan: { lines: string[]; accent: string };
  motto: string;
  mottoNote: string;
  preface: { title: string; first: string[]; second: string[]; near: string[]; far: string[] };
  about: { title: string; pages: StoryPage[] };
  director: { title: string; pages: StoryPage[] };
  licence: { title: string; rows: [string, string][] };
  services: {
    publishing: { title: string; items: string[] };
    digital: { title: string; lead: string; items: string[]; unifiedTitle: string; unified: string };
    org: { title: string; text: string };
    intl: { title: string; lead: string; groups: { title: string; text: string }[] };
  };
};

const fa: Story = {
  name: "انتشارات سینانگار",
  slogan: { lines: ["انتشارات سینانگار", "از اندیشه تا واژه،", "از واژه تا افق‌های نو"], accent: "افق‌های نو" },
  motto: "انجام کارهای دشوار",
  mottoNote: "شعار سینانگار از نخستین روز",
  preface: {
    title: "پیش‌نوشتار",
    first: [
      "چاپ کتاب، اولین چیزی است که با شنیدن کلمۀ «انتشارات» به ذهن متبادر می‌شود. تولید کتاب ــ از گام‌های نخست، که شامل تحقیق، تألیف یا ترجمه است، تا مراحل آخر، یعنی چاپ و صحافی و توزیع ــ فرآیندی طولانی، دقیق و پرزحمت است، که در سایۀ دانش‌های گوناگون به‌وسیلۀ افراد متعدد میسر می‌شود.",
      "اما امروزه با پیشرفت‌های شگفت‌انگیز و پرسرعت دانش، فناوری و ارتباطات، تولید آثار علمی، فرهنگی و هنری به چاپ کتاب منحصر نمی‌شود. کتاب‌خوان‌های قدیم، به سایت‌ها، اپلیکیشن‌ها، پادکست‌ها، کتابخانه‌های دیجیتال و هوش مصنوعی علاقه‌مند شده‌اند.",
    ],
    second: [
      "انتشارات سینانگار، با بهره‌گیری از سابقۀ درخشان خود و تلفیق آن با دانش روز دنیا، بسته‌هایی را شامل تمامی موارد فوق برای شما به ارمغان آورده است؛ از طراحی، آماده‌سازی و انتشار آثار کاغذی تا پلتفرم‌های دیجیتال.",
      "این بدین معناست که لازم نیست برای تولید هر بخش از یک بستۀ علمی، هنری، فرهنگی یا آموزشی به جاهای متعدد مراجعه کنید. بلکه با مراجعه به ما می‌توانید هرآنچه مورد نیاز شماست، به صورت کاملاً حرفه‌ای و یکجا دریافت کنید.",
    ],
    // the words the journey passes close to: the old craft first, then the new media
    near: ["تحقیق،", "تألیف", "ترجمه", "چاپ", "صحافی", "توزیع"],
    far: ["سایت‌ها،", "اپلیکیشن‌ها،", "پادکست‌ها،", "کتابخانه‌های", "دیجیتال", "هوش", "مصنوعی"],
  },
  about: {
    title: "دربارۀ سینانگار",
    pages: [
      {
        head: "آغاز",
        text: [
          "انتشارات سینانگار در سال ۱۳۷۴ هجری شمسی توسط استاد عباس حاجی‌آقاجانی (از مؤسسین انتشارات سروش) تأسیس شد. از ابتدا با شعار «انجام کارهای دشوار» به جامعۀ نشر ایران ورود یافت و دیری نگذشت که جای خود را در عالم نشر باز کرد.",
        ],
        photo: "p04",
      },
      {
        head: "اوج",
        text: [
          "این روند با انجام بی‌نقص امور فنی نشریۀ وزین «نامۀ فرهنگستان» به اوج خود رسید؛ چنان‌که به طور مثال، مرحوم استاد احمد تفضلی تصمیم گرفت مقالات خود را، پس از سال‌ها، به‌واسطۀ سینانگار در ایران چاپ کند؛ و مرحوم دکتر سلیم نیساری، پس از سال‌ها ترس از غلط‌های چاپی، به این نتیجه رسید که می‌تواند تصحیح خود بر «دیوان حافظ» را که نتیجۀ پنجاه سال زحمت مستمر و به‌طور وسواس‌گونه‌ای دقیق بود، برای انتشار به سینانگار بسپارد.",
        ],
        photo: "p05",
      },
      {
        head: "امروز",
        text: [
          "گرچه امروز، بنیان‌گذار سینانگار در بین ما نیست، اما ادامۀ روش خردمندانه، مسئولانه و علمی ایشان باعث شده که اساتیدی چون دکتر حسین محی‌الدین الهی قمشه‌ای، دکتر محمدرضا شفیعی کدکنی، دکتر حسن انوری، و دیگرانی که ذکر نام ایشان فهرستی بلندبالا خواهد شد، و البته تعدادی از ناشران معتبر خصوصی و دولتی، به‌طور پیوسته، همکاری با انتشارات سینانگار را برگزینند.",
        ],
        photo: "p11",
      },
    ],
  },
  director: {
    title: "دربارۀ مدیر مسئول",
    pages: [
      {
        head: "میراث",
        text: [
          "سینا حاجی‌آقاجانی، فرزند ارشد عباس، بنا بر وصیت پدر و استاد خود، پس از ایشان مسئولیت مدیریت انتشارات سینانگار را بر عهده گرفت و آنچه از پدر آموخته بود را به کار بست.",
          "سینا، دانش‌آموختۀ رشتۀ ادبیات انگلیسی، و از دوران نوجوانی علاقه‌مند به شعر و ادبیات بود.",
        ],
        photo: "p06",
      },
      {
        head: "قلم",
        text: [
          "در حال حاضر، از او چند کتاب شعر و یک رمان کوتاه به چاپ رسیده که مورد تشویق استادان بزرگی چون آنان که پیش از این نام برده شد، قرار گرفته است. ویرایش آثار باارزشی در زمینۀ ادبیات، تبلیغات و برندسازی بر عهدۀ او گذاشته شده.",
        ],
        photo: "p09",
      },
      {
        head: "نگاه",
        text: [
          "همچنین در طراحی گرافیک آثاری آفریده که طراحی جلد چند کتاب و پوستر و بیلبورد و لوگوی مؤسسه‌ها و دانشگاه‌های معتبر از جملۀ آنها است. برخی عکس‌هایش برندۀ جوایزی شده‌اند. در مدیریت امور فرهنگی نیز سابقه‌هایی، علاوه بر مدیریت انتشارات سینانگار، در کارنامۀ اوست.",
        ],
        photo: "p08",
      },
      {
        head: "کارنامه",
        text: ["برخی آثار او عبارت‌اند از:"],
        list: ["حدیث سینۀ سینا (شعر)", "اوهام دامنگیر (شعر)", "فرصت نبود (شعر)", "یادداشت میخائیل (رمان)", "زیر آوار (نمایشنامۀ رادیویی)", "و..."],
        photo: "p13",
      },
    ],
  },
  licence: {
    title: "شناسنامۀ نشر",
    rows: [
      ["نام", "انتشارات سینانگار"],
      ["پروانۀ نشر", "شمارۀ ۱۵۴۱"],
      ["تاریخ تأسیس", "۱۳۷۴/۰۳/۱۶"],
      ["بنیان‌گذار", "استاد عباس حاجی‌آقاجانی"],
      ["مدیر مسئول", "سینا حاجی‌آقاجانی"],
      ["مرجع صدور", "وزارت فرهنگ و ارشاد اسلامی"],
    ],
  },
  services: {
    publishing: {
      title: "خدمات نشر",
      items: ["طراحی انواع کتاب و فرهنگ", "تألیف", "ترجمه", "ویرایش", "حروف‌نگاری", "صفحه‌آرایی", "طراحی جلد", "آماده‌سازی و تولید محتوا"],
    },
    digital: {
      title: "خدمات دیجیتال",
      lead: "فناوری و محصولات دیجیتال",
      items: ["طراحی سایت", "طراحی و توسعۀ اپلیکیشن", "راهکارهای دیجیتال"],
      unifiedTitle: "راهکارهای یکپارچه",
      unified:
        "مزیت سینانگار این است که می‌تواند محتوا، زبان، طراحی و فناوری را در قالب یک محصول واحد عرضه کند. یعنی مشتری به‌جای قرارداد با چند شرکت و گروه مختلف، با یک مجموعه طرف است.",
    },
    org: { title: "خدمات سازمانی", text: "پذیرش و مدیریت پروژه‌های بزرگ فرهنگی و انتشاراتی" },
    intl: {
      title: "همکاری بین‌المللی",
      lead: "معرفی خدمات فارسی به مشتریان خارجی",
      groups: [
        { title: "نشر و ادبیات", text: "ویرایش و بازخوانی کتاب‌های فارسی، آماده‌سازی آثار برای انتشار" },
        { title: "فناوری و هوش مصنوعی", text: "ارزیابی متون فارسی، کنترل کیفیت زبانی خروجی هوش مصنوعی، داده‌سازی زبانی" },
        { title: "ترجمه و بومی‌سازی", text: "ویرایش، ترجمه، بومی‌سازی محصولات و وب‌سایت‌ها برای مخاطب فارسی‌زبان" },
        { title: "پژوهش و آموزش", text: "ویرایش مقالات و کتاب‌های فارسی، تولید محتوای آموزشی و فرهنگی" },
      ],
    },
  },
};

const en: Story = {
  name: "Sinanegar Publishers",
  slogan: { lines: ["Sinanegar Publishers", "from thought to word,", "from word to new horizons"], accent: "new horizons" },
  motto: "Doing the difficult work",
  mottoNote: "Sinanegar’s motto since its first day",
  preface: {
    title: "Preface",
    first: [
      "Printing books is the first thing that comes to mind on hearing the word “publishing”. Making a book — from the first steps of research, writing or translation to the last ones of printing, binding and distribution — is a long, exacting and laborious process, made possible by many kinds of knowledge and by many hands.",
      "Today, however, with the astonishing and rapid advances of knowledge, technology and communication, the making of scholarly, cultural and artistic works is no longer confined to the printed book. The book readers of old have taken to websites, applications, podcasts, digital libraries and artificial intelligence.",
    ],
    second: [
      "Sinanegar Publishers, drawing on its distinguished record and joining it to the knowledge of the day, brings you packages that cover all of the above — from the design, preparation and publication of works on paper to digital platforms.",
      "This means you need not go to several places for each part of a scholarly, artistic, cultural or educational package. Come to us, and receive everything you need, entirely professionally and in one place.",
    ],
    near: ["research,", "writing", "translation", "printing,", "binding", "distribution"],
    far: ["websites,", "applications,", "podcasts,", "digital", "libraries", "artificial", "intelligence."],
  },
  about: {
    title: "About Sinanegar",
    pages: [
      {
        head: "The beginning",
        text: [
          "Sinanegar Publishers was founded in 1374 SH (1995) by Ostad Abbas Haji-Aghajani, one of the founders of Soroush Press. From the start it entered Iran’s publishing community with the motto “doing the difficult work”, and before long it had made its place in the world of publishing.",
        ],
        photo: "p04",
      },
      {
        head: "The height",
        text: [
          "This course reached its height with the flawless handling of the technical production of the distinguished journal Nāme-ye Farhangestān; so much so that the late Professor Ahmad Tafazzoli decided, after years, to have his articles printed in Iran through Sinanegar; and the late Dr Salim Neysari, after years of dreading printing errors, concluded that he could entrust his edition of the Divan of Hafez — the fruit of fifty years of continuous and almost obsessively precise labour — to Sinanegar for publication.",
        ],
        photo: "p05",
      },
      {
        head: "Today",
        text: [
          "Although the founder of Sinanegar is no longer among us, the continuation of his wise, responsible and scholarly method has led masters such as Dr Hossein Mohyeddin Elahi Ghomshei, Dr Mohammad-Reza Shafiei Kadkani, Dr Hassan Anvari and others — whose names would make a long list — and of course a number of reputable private and state publishers, to choose, continuously, to work with Sinanegar Publishers.",
        ],
        photo: "p11",
      },
    ],
  },
  director: {
    title: "The managing director",
    pages: [
      {
        head: "Inheritance",
        text: [
          "Sina Haji-Aghajani, Abbas’s eldest son, took on the management of Sinanegar Publishers after him, in accordance with the will of his father and teacher, and put to work what he had learned from him.",
          "A graduate in English literature, Sina had been drawn to poetry and literature since his teens.",
        ],
        photo: "p06",
      },
      {
        head: "The pen",
        text: [
          "Several books of his poetry and a short novel have been published, and have been praised by great masters such as those named before. The editing of valuable works in literature, advertising and branding has been entrusted to him.",
        ],
        photo: "p09",
      },
      {
        head: "The eye",
        text: [
          "In graphic design, too, he has created works that include the covers of several books, posters and billboards, and the logos of reputable institutes and universities. Some of his photographs have won awards. In cultural management he also has a record beyond running Sinanegar Publishers.",
        ],
        photo: "p08",
      },
      {
        head: "Works",
        text: ["Some of his works:"],
        list: ["Hadis-e Sine-ye Sina (poetry)", "Owhām-e Dāmangir (poetry)", "Forsat Nabud (poetry)", "Yāddāsht-e Mikhāil (novel)", "Zir-e Āvār (radio play)", "and more."],
        photo: "p13",
      },
    ],
  },
  licence: {
    title: "Imprint",
    rows: [
      ["Name", "Sinanegar Publishers"],
      ["Publishing licence", "No. 1541"],
      ["Founded", "6 June 1995 (16 Khordad 1374)"],
      ["Founder", "Ostad Abbas Haji-Aghajani"],
      ["Managing director", "Sina Haji-Aghajani"],
      ["Issued by", "Ministry of Culture and Islamic Guidance, Iran"],
    ],
  },
  services: {
    publishing: {
      title: "Publishing services",
      items: ["Design of books and dictionaries of every kind", "Authorship", "Translation", "Editing", "Typesetting", "Page layout", "Cover design", "Preparation and content production"],
    },
    digital: {
      title: "Digital services",
      lead: "Technology and digital products",
      items: ["Website design", "Application design and development", "Digital solutions"],
      unifiedTitle: "Integrated solutions",
      unified:
        "Sinanegar’s advantage is that it can deliver content, language, design and technology as one single product. Instead of contracts with several companies and teams, the client deals with one house.",
    },
    org: { title: "Organisational services", text: "Accepting and managing large cultural and publishing projects" },
    intl: {
      title: "International collaboration",
      lead: "Persian-language services for clients abroad",
      groups: [
        { title: "Publishing and literature", text: "Editing and proofreading Persian books, preparing works for publication" },
        { title: "Technology and AI", text: "Evaluating Persian texts, linguistic quality control of AI output, language data creation" },
        { title: "Translation and localisation", text: "Editing, translation, and localisation of products and websites for Persian-speaking audiences" },
        { title: "Research and education", text: "Editing Persian articles and books, producing educational and cultural content" },
      ],
    },
  },
};

export const STORY: Record<Lang, Story> = { fa, en };
