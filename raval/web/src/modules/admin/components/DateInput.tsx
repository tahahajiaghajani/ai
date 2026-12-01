// The shared JalaliDateInput under the admin pages' name (same contract: the value is ISO — "yyyy-mm-dd" for dates, a
// UTC instant for date-times; only the display is Jalali). The admin pages had their own copy of the picker, which
// filled in today on focus and committed half-typed dates (year 2304); the shared input does neither.
export { JalaliDateInput as DateInput } from "@/components/JalaliDateInput";
