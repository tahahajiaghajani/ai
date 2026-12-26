// A step's field states (its raval config: defaultFieldState, fieldStates): labels and tag colours shared by the field-state
// matrix and the properties panel.
export const FIELD_STATES = [
  { value: "", label: "—" },
  { value: "hidden", label: "پنهان" },
  { value: "readonly", label: "فقط خواندنی" },
  { value: "editable", label: "قابل ویرایش" },
  { value: "required", label: "الزامی" },
];

export const FIELD_STATE_COLORS: Record<string, string> = { hidden: "default", readonly: "blue", editable: "green", required: "red" };

export const fieldStateLabel = (state: string) => FIELD_STATES.find((s) => s.value === state)?.label ?? state;
