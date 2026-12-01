// The form schema shared by the form designer, the renderer, process tasks, reports and the server
// (server: Core/Forms/FormContracts.cs). Owned by the forms module; other modules only read it.
import type { Condition } from "@/lib/conditions";
import type { Principal } from "@/components/PrincipalPicker";

export type FieldType =
  | "text" | "textarea" | "richtext" | "number" | "currency" | "percent" | "email" | "mobile" | "phone"
  | "nationalCode" | "legalId" | "sheba" | "card" | "postalCode"
  | "date" | "datetime" | "time"
  | "select" | "multiselect" | "radio" | "checkbox" | "checkboxes" | "switch" | "rating" | "slider"
  | "user" | "users" | "group" | "orgUnit"
  | "file" | "files" | "image" | "signature"
  | "lookup" | "grid" | "calc" | "html" | "divider" | "hidden" | "autonumber";

export type ContainerType = "section" | "columns" | "tabs";

export interface Option { value: string; label: string }

export interface OptionsSource {
  /** records of another form (cascading lookups) */
  type: "form";
  formKey: string;
  valueField: string;
  labelField: string;
  filter?: Condition;
  /** field of this form whose value filters the lookup (cascade), e.g. province → city */
  dependsOn?: { field: string; targetField: string };
}

export interface Validation {
  min?: number;
  max?: number;
  minLength?: number;
  maxLength?: number;
  pattern?: string;
  patternMessage?: string;
  /** expression over the form values, `value` is this field's value; falsy = invalid */
  expr?: string;
  exprMessage?: string;
}

export interface FieldComponent {
  type: FieldType;
  key: string;
  label: string;
  placeholder?: string;
  help?: string;
  required?: boolean;
  default?: unknown;
  validation?: Validation;
  /** expressions over the form values (helpers of lib/expr.ts) */
  visibleIf?: string;
  requiredIf?: string;
  readOnlyIf?: string;
  calc?: string;
  options?: Option[];
  optionsSource?: OptionsSource;
  /** grid: its columns */
  components?: FieldComponent[];
  minRows?: number;
  maxRows?: number;
  /** grid: keys of numeric columns summed in a total row */
  totals?: string[];
  /** currency: show the amount in Persian words */
  showWords?: boolean;
  /** number of decimals for number/percent */
  decimals?: number;
  /** sensitive fields are masked for people without "sensitive" permission and never sent to AI */
  sensitive?: boolean;
  mask?: "last4" | "all";
  access?: { hiddenFor?: Principal[]; readOnlyFor?: Principal[] };
  /** a unique value among the form's records */
  unique?: boolean;
  /** create a database index for fast filtering and reports */
  indexed?: boolean;
  /** html: static content (sanitised on render) */
  content?: string;
  /** grid span out of 24 inside columns */
  width?: number;
  /** file types accepted (".pdf,.jpg") */
  accept?: string;
  maxSizeMb?: number;
}

export interface SectionComponent { type: "section"; key: string; label?: string; collapsible?: boolean; visibleIf?: string; components: Component[] }
export interface ColumnsComponent { type: "columns"; key: string; visibleIf?: string; columns: { width: number; components: Component[] }[] }
export interface TabsComponent { type: "tabs"; key: string; visibleIf?: string; tabs: { key: string; label: string; components: Component[] }[] }

export type Component = FieldComponent | SectionComponent | ColumnsComponent | TabsComponent;

export interface FormSettings {
  numbering?: { prefix?: string; yearly?: boolean; digits?: number };
  /** "{{fullName}} — {{amount}}" */
  titleTemplate?: string;
  submitLabel?: string;
  allowDraft?: boolean;
  /** SharePoint's item-level permissions of a list */
  itemLevel?: { read?: "all" | "own"; edit?: "all" | "own" | "none" };
}

export interface FormSchema {
  components: Component[];
  settings?: FormSettings;
}

/** Per process step: a field's state overrides the schema (hidden / readonly / editable / required). */
export type FieldState = "hidden" | "readonly" | "editable" | "required";
export type FieldStates = Record<string, FieldState>;

export const CONTAINER_TYPES: ContainerType[] = ["section", "columns", "tabs"];
export const isContainer = (c: Component): c is SectionComponent | ColumnsComponent | TabsComponent => (CONTAINER_TYPES as string[]).includes(c.type);
export const NON_VALUE_TYPES: FieldType[] = ["html", "divider"];

/** Every field (not containers) in document order, grids included as one field. */
export function flattenFields(components: Component[]): FieldComponent[] {
  const out: FieldComponent[] = [];
  const walk = (list: Component[]) => {
    for (const c of list) {
      if (c.type === "section") walk(c.components);
      else if (c.type === "columns") c.columns.forEach((col) => walk(col.components));
      else if (c.type === "tabs") c.tabs.forEach((t) => walk(t.components));
      else if (!NON_VALUE_TYPES.includes((c as FieldComponent).type)) out.push(c as FieldComponent);
    }
  };
  walk(components);
  return out;
}

export const FIELD_TYPE_LABELS: Record<FieldType, string> = {
  text: "متن کوتاه", textarea: "متن بلند", richtext: "متن قالب‌دار", number: "عدد", currency: "مبلغ (ریال)", percent: "درصد",
  email: "ایمیل", mobile: "تلفن همراه", phone: "تلفن", nationalCode: "کد ملی", legalId: "شناسهٔ ملی", sheba: "شبا", card: "شمارهٔ کارت",
  postalCode: "کد پستی", date: "تاریخ", datetime: "تاریخ و ساعت", time: "ساعت", select: "فهرست کشویی", multiselect: "چندانتخابی",
  radio: "گزینه‌ای", checkbox: "تیک", checkboxes: "چند تیک", switch: "روشن/خاموش", rating: "امتیاز", slider: "اسلایدر",
  user: "کاربر", users: "چند کاربر", group: "گروه", orgUnit: "واحد سازمانی", file: "فایل", files: "چند فایل", image: "تصویر",
  signature: "امضا", lookup: "ارجاع به فرم دیگر", grid: "جدول تکرارشونده", calc: "محاسباتی", html: "متن ثابت", divider: "جداکننده",
  hidden: "پنهان", autonumber: "شمارهٔ خودکار",
};
