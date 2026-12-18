# CustomDatePicker Direct Month & Year Navigation

## 1. Why Month & Year Navigation Was Added

Previously, `CustomDatePicker` (`FrontEnd/src/components/CustomDatePicker.jsx`) only offered **Previous month** and **Next month** arrow buttons in its calendar header. Selecting a historical employment date (for example, December 2016 in `EmployeeFormModal`) required clicking the previous-month arrow over 100 times.

Direct **Month** and **Year** selectors in the calendar header allow users to jump straight to any month and year while preserving the existing arrow buttons, date-only semantics, Early Validation, and Leave Request overlap checking.

---

## 2. How the Navigation Controls Work

Inside `.calendar-header`, `CustomDatePicker` renders four coordinated controls:

1. **Previous month button** (`aria-label="Previous month"`) — Moves back one month (handling January → December year rollover).
2. **Month selector** (`<select aria-label="Select month">`) — Lists all 12 months (`January`–`December`).
3. **Year selector** (`<select aria-label="Select year">`) — Lists the available years in ascending order.
4. **Next month button** (`aria-label="Next month"`) — Moves forward one month (handling December → January year rollover).

A visually hidden live region (`.month-year.sr-only`, `aria-live="polite"`) announces the active `Month Year` label for assistive technologies and preserves backward compatibility with existing selectors.

### Key Interaction Guarantees

- **Navigation never mutates the field value:** Changing the month selector, changing the year selector, or clicking Previous/Next updates only the internal viewed calendar (`viewSelection`). `onChange` is **only** called when the user clicks an actual calendar day button.
- **No accidental overlap or validation triggers during browsing:** Because `onChange` is not fired during month/year browsing, Leave Request overlap preflight requests (`POST /api/transactions/check-overlap`) are not sent until a valid day is selected.
- **Previously selected dates stay selected:** Navigating away from the currently selected month keeps `value` intact and highlights that date again when returning to its month.
- **Month-length and leap-year safety:** Viewed dates are normalized to day `1` (`new Date(year, month, 1)`), preventing day-31 or leap-day (`Feb 29`) rollovers when switching months or years. February renders 29 days in leap years (`2000`, `2024`) and 28 days in non-leap years (`2025`, `2100`).
- **Keyboard & focus accessibility:** Native `<select>` elements avoid nested custom popups inside modals, support full keyboard navigation and typeahead search, include visible `:focus-visible` outlines, expose `role="dialog"` / `aria-haspopup="dialog"` / `aria-expanded`, and close cleanly on `Escape` (returning focus to the trigger button).

---

## 3. Year-Range Behavior

`CustomDatePicker` separates **navigation options** from **domain validation rules**:

- **Default range:** `1950` through `Math.max(2100, currentYear + 10)` (currently `1950–2100`).
  - Covers historical employee hire dates (`DateOfEmployment` in `EmployeesController.cs` has no lower year limit in the database, only `<= DateTime.Today`).
  - Covers the full leave request supported range (`2000–2100` in `TransactionDtos.cs` and `TransactionRequestValidator.cs`).
- **Optional overrides:** Callers may pass optional `minYear` / `maxYear` integer props to customize the default navigation bounds.
- **Always includes active years:** Regardless of default or custom bounds, `buildYearOptions` automatically expands the list if the currently selected `value` year or currently viewed calendar year lies outside `[minYear, maxYear]`. Existing records can always be displayed and navigated without clipping.
- **No validation policy changes:** Navigation bounds do not replace Early Validation or backend validation.

---

## 4. Props & Backward Compatibility

All existing consumers (`RequestForm`, `EmployeeFormModal`, `MyRequests`, `AllRequests`, `TeamRequests`, `History`, `Dashboard`) continue working with zero breaking changes.

| Prop | Type | Default | Description |
| --- | --- | --- | --- |
| `value` | `string` | `''` | Selected date-only ISO string (`YYYY-MM-DD`). |
| `onChange` | `(isoDate: string) => void` | — | Called only when a calendar day is clicked. |
| `onBlur` | `() => void` | `undefined` | Called when focus leaves the picker container or `Escape` closes an open popup. |
| `label` | `string` | `undefined` | Visible label and accessible name for the trigger and dialog. |
| `placeholder` | `string` | `"Select date"` | Placeholder shown when `value` is empty. |
| `id` | `string` | `undefined` | Trigger button `id`, linked via `htmlFor` on the label. |
| `error` | `string \| null` | `undefined` | Enables invalid red border styling and `aria-invalid="true"`. |
| `ariaDescribedBy` | `string` | `undefined` | Links the trigger to an inline `<FieldError id={...} />`. |
| `disabled` | `boolean` | `false` | Disables the trigger and prevents opening, navigating, or selecting dates. |
| `minYear` | `number` | `1950` | Optional lower navigation year (auto-expanded if `value`/viewed year is earlier). |
| `maxYear` | `number` | `Math.max(2100, currentYear + 10)` | Optional upper navigation year (auto-expanded if `value`/viewed year is later). |

### Usage Examples

**Historical employment date (`FrontEnd/src/components/EmployeeFormModal.jsx`):**

```jsx
<CustomDatePicker
    label="Date of Employment *"
    value={formData.dateOfEmployment}
    onChange={(val) => handleCustomChange('dateOfEmployment', val)}
    error={errors.dateOfEmployment}
/>
```

**Validated leave request date (`FrontEnd/src/components/RequestForm.jsx`):**

```jsx
<CustomDatePicker
    id="request-end-date"
    label="End Date *"
    value={formData.endDate}
    onChange={(val) => handleCustomChange('endDate', val)}
    onBlur={() => handleBlur('endDate')}
    error={endDateA11y.error}
    ariaDescribedBy={endDateA11y.ariaDescribedBy}
/>
<FieldError id={endDateA11y.errorId} error={endDateA11y.error} />
```

---

## 5. Date-Only Behavior

`CustomDatePicker` uses RMS's local date-only helpers:

- `formatDateOnly` and `parseDateOnly` (`FrontEnd/src/utils/dateOnly.js`) construct and format local calendar dates (`new Date(year, month, day)` → `YYYY-MM-DD`) without UTC conversion.
- `parseStrictDateOnly` (`FrontEnd/src/validation/dateValidation.js`) validates incoming `YYYY-MM-DD` strings before rendering so malformed values never produce `"Invalid Date"` in the calendar or trigger label.

---

## 6. Test Commands

Run from `FrontEnd/`:

```powershell
npm test
npm run lint
npm run build
```

Focused date picker tests live in `FrontEnd/src/components/CustomDatePicker.test.js` and run automatically as part of `npm test` alongside `RequestForm.test.js` and the validation unit tests.
