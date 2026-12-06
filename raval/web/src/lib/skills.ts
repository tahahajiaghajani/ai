// Skill levels of people (iam.user_skills.level, 1–5): shown on the «مهارت‌ها و ظرفیت» page and in the designer's skill rule.
export const SKILL_LEVELS: { value: number; label: string }[] = [
  { value: 1, label: "آشنا" },
  { value: 2, label: "مقدماتی" },
  { value: 3, label: "کاربلد" },
  { value: 4, label: "پیشرفته" },
  { value: 5, label: "خبره" },
];

export const skillLevelLabel = (level?: number | null) => SKILL_LEVELS.find((l) => l.value === level)?.label ?? "—";

/** Working days of a work profile, 0 = Saturday … 6 = Friday (as the business calendar). */
export const WEEK_DAYS: { value: number; label: string }[] = [
  { value: 0, label: "شنبه" },
  { value: 1, label: "یکشنبه" },
  { value: 2, label: "دوشنبه" },
  { value: 3, label: "سه‌شنبه" },
  { value: 4, label: "چهارشنبه" },
  { value: 5, label: "پنجشنبه" },
  { value: 6, label: "جمعه" },
];
