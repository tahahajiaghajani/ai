// An infographic's number widgets on the screen, in its print and in its image: «عدد با نماد», «نمادنگار», «مقایسهٔ دوتایی»
// and «متن با عدد». Every number is read from the widget's report result as the viewer got it (infographic.ts), never typed.
import type { ComponentType } from "react";
import { Alert, Space } from "antd";
import {
  AlertOutlined, BankOutlined, CalendarOutlined, CarOutlined, CheckCircleOutlined, ClockCircleOutlined, CloseCircleOutlined,
  CreditCardOutlined, EnvironmentOutlined, FileDoneOutlined, FileTextOutlined, FlagOutlined, GiftOutlined, HeartOutlined,
  HomeOutlined, MailOutlined, ManOutlined, MedicineBoxOutlined, MoneyCollectOutlined, PhoneOutlined, ReadOutlined,
  RocketOutlined, SafetyOutlined, ShopOutlined, SmileOutlined, StarOutlined, TeamOutlined, ThunderboltOutlined, ToolOutlined,
  TrophyOutlined, TruckOutlined, UserOutlined, WalletOutlined, WomanOutlined,
} from "@ant-design/icons";
import { faNum } from "@/lib/persian";
import type { QueryResult, Widget } from "./api";
import { compareOf, fillParts, ICON_COUNTS, iconOf, type IconName, ICONS, pictogramOf, statOf, type FigureSpec } from "./infographic";

/** Each icon a stat or a pictogram may take, bundled with the app (nothing is fetched), and its name for the picker. */
export const FIGURE_ICONS: Record<IconName, { icon: ComponentType<{ className?: string }>; label: string }> = {
  user: { icon: UserOutlined, label: "شخص" },
  team: { icon: TeamOutlined, label: "گروه" },
  man: { icon: ManOutlined, label: "مرد" },
  woman: { icon: WomanOutlined, label: "زن" },
  file: { icon: FileTextOutlined, label: "پرونده" },
  done: { icon: FileDoneOutlined, label: "پروندهٔ انجام‌شده" },
  home: { icon: HomeOutlined, label: "خانه" },
  bank: { icon: BankOutlined, label: "بانک" },
  shop: { icon: ShopOutlined, label: "فروشگاه" },
  car: { icon: CarOutlined, label: "خودرو" },
  truck: { icon: TruckOutlined, label: "کامیون" },
  medicine: { icon: MedicineBoxOutlined, label: "دارو و درمان" },
  heart: { icon: HeartOutlined, label: "قلب" },
  money: { icon: MoneyCollectOutlined, label: "پول" },
  wallet: { icon: WalletOutlined, label: "کیف پول" },
  card: { icon: CreditCardOutlined, label: "کارت بانکی" },
  check: { icon: CheckCircleOutlined, label: "تأیید" },
  close: { icon: CloseCircleOutlined, label: "رد" },
  clock: { icon: ClockCircleOutlined, label: "ساعت" },
  calendar: { icon: CalendarOutlined, label: "تقویم" },
  bolt: { icon: ThunderboltOutlined, label: "انرژی" },
  trophy: { icon: TrophyOutlined, label: "جام" },
  star: { icon: StarOutlined, label: "ستاره" },
  flag: { icon: FlagOutlined, label: "پرچم" },
  location: { icon: EnvironmentOutlined, label: "مکان" },
  phone: { icon: PhoneOutlined, label: "تلفن" },
  mail: { icon: MailOutlined, label: "نامه" },
  tool: { icon: ToolOutlined, label: "ابزار" },
  shield: { icon: SafetyOutlined, label: "ایمنی" },
  book: { icon: ReadOutlined, label: "کتاب" },
  rocket: { icon: RocketOutlined, label: "موشک" },
  smile: { icon: SmileOutlined, label: "رضایت" },
  alert: { icon: AlertOutlined, label: "هشدار" },
  gift: { icon: GiftOutlined, label: "هدیه" },
};

export const ICON_OPTIONS = ICONS.map((name) => {
  const { icon: Icon, label } = FIGURE_ICONS[name];
  return { value: name, label: <Space size={6}><Icon />{label}</Space>, title: label };
});

/** The placeholders a callout's text may hold, with their names in words (the editor inserts them). */
export const PLACEHOLDER_NAMES: [string, string][] = [
  ["{value}", "مقدار"], ["{total}", "کل"], ["{share}", "سهم از کل"], ["{prev}", "دورهٔ قبل"], ["{change}", "تغییر"],
  ["{period}", "دوره"], ["{prevPeriod}", "دورهٔ مقایسه"], ["{count}", "تعداد گروه‌ها"], ["{top}", "بیشترین"],
  ["{top.value}", "مقدار بیشترین"], ["{bottom}", "کمترین"], ["{bottom.value}", "مقدار کمترین"],
];

const NO_MEASURE = "سنجهٔ این بخش در گزارشش نیست؛ بخش را ویرایش کنید.";
export const NO_PICTOGRAM = "نمادنگار سهم یک گروه از کل را نشان می‌دهد: گروهی از گزارشی با شمارش یا جمع، یا سنجه‌ای درصدی را انتخاب کنید.";
export const NO_PAIR = "برای مقایسه، گروه دوم را انتخاب کنید یا در گزارش «مقایسه با دورهٔ قبل» را روشن کنید.";

export const figureSpec = (w: Widget): FigureSpec => ({ measure: w.measure, row: w.row, other: w.other, icons: w.icons, title: w.title });

const Unavailable = ({ text }: { text: string }) => <Alert type="info" showIcon title={text} />;

/** One number widget of a dashboard or an infographic, drawn from its report's result. */
export function FigureView({ w, result }: { w: Widget; result: QueryResult }) {
  const spec = figureSpec(w);
  const title = w.title?.trim() ? <div className="rpt-figure-title">{w.title}</div> : null;
  switch (w.type) {
    case "stat": {
      const stat = statOf(result, spec);
      if (!stat) return <Unavailable text={NO_MEASURE} />;
      const Icon = FIGURE_ICONS[iconOf("stat", w.icon)].icon;
      return (
        <div className="rpt-stat">
          <span className="rpt-stat-icon" aria-hidden><Icon /></span>
          <div className="rpt-stat-body">
            <div className="rpt-stat-value">{stat.text}</div>
            <div className="rpt-stat-label">{stat.label}</div>
            {stat.change && <div className="rpt-stat-delta">{stat.change}{result.comparePeriod ? ` نسبت به ${result.comparePeriod.label}` : ""}</div>}
          </div>
        </div>
      );
    }
    case "pictogram": {
      const p = pictogramOf(result, spec);
      if (!p) return <>{title}<Unavailable text={statOf(result, spec) ? NO_PICTOGRAM : NO_MEASURE} /></>;
      const Icon = FIGURE_ICONS[iconOf("pictogram", w.icon)].icon;
      const label = statOf(result, { ...spec, title: null })!.label;
      return (
        <div className="rpt-pictogram">
          {title}
          <div className={`rpt-pictogram-icons rpt-pictogram-${p.of}`} role="img" aria-label={p.caption}>
            {Array.from({ length: p.of }, (_, i) => <Icon key={i} className={i < p.filled ? "on" : "off"} />)}
          </div>
          <div className="rpt-pictogram-caption">
            <b>{p.caption}</b> <span>{label} ({p.share})</span>
          </div>
        </div>
      );
    }
    case "compare": {
      const pair = compareOf(result, spec);
      if (!pair) return <>{title}<Unavailable text={statOf(result, spec) ? NO_PAIR : NO_MEASURE} /></>;
      return (
        <div className="rpt-compare-box">
          {title}
          <div className="rpt-compare">
            <div className="rpt-compare-side"><div className="rpt-compare-value">{pair.a.text}</div><div className="rpt-compare-label">{pair.a.label}</div></div>
            <div className="rpt-compare-vs">در برابر</div>
            <div className="rpt-compare-side"><div className="rpt-compare-value">{pair.b.text}</div><div className="rpt-compare-label">{pair.b.label}</div></div>
          </div>
          {pair.sentence && <div className="rpt-compare-sentence">{pair.sentence}</div>}
        </div>
      );
    }
    case "callout":
      return (
        <div className="rpt-callout">
          {title}
          <p>{fillParts(w.text ?? "", result, spec).map((part, i) => (part.value ? <b key={i}>{part.text}</b> : <span key={i}>{part.text}</span>))}</p>
        </div>
      );
    default:
      return null;
  }
}

/** The count of icons a pictogram may draw, for its picker. */
export const ICON_COUNT_OPTIONS = ICON_COUNTS.map((n) => ({ value: n, label: `${faNum(n)} نماد` }));
