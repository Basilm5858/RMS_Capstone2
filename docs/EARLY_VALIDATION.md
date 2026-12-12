# RMS Frontend Early Validation Guide

## 1. What Early Validation Means

**Early Validation** gives users immediate, inline feedback directly beneath each form field as soon as they enter or leave an invalid value, without waiting for them to click **Submit**.

In RMS, Early Validation follows four core principles:

1. **Clean initial state** — Opening a new form shows no validation errors and no red borders on untouched fields.
2. **Immediate feedback on interaction** — Changing or blurring a field validates it right away and clears the error automatically once fixed.
3. **Cross-field awareness** — Changing a field revalidates dependent fields (for example, `startDate` and `endDate`) without creating duplicate or contradictory messages.
4. **Backend authority preserved** — Client-side validation mirrors verified backend rules to prevent avoidable round-trips, while ASP.NET Core DTO validation and domain validators remain the final source of truth.

---

## 2. Architecture Overview

The reusable validation foundation introduces zero new runtime dependencies and is split into pure, framework-agnostic logic and thin UI bindings:

| File | Responsibility |
| --- | --- |
| `FrontEnd/src/validation/dateValidation.js` | Timezone-safe date-only parsing (`parseStrictDateOnly`), numeric comparison (`compareDateOnly`), backend year-range checks (`2000–2100`), local-day helpers (`getTodayDateOnly`, `isDateBeforeToday`), and `createDateOnlyValidator`. |
| `FrontEnd/src/validation/validationEngine.js` | Pure validation state machine (`createInitialValidationState`, `applyFieldChange`, `applyFieldBlur`, `applyFormSubmit`, `setFieldClientError`, `clearFieldsValidation`, `mapBackendErrors`, `applyServerValidationErrors`). |
| `FrontEnd/src/validation/useEarlyValidation.js` | React hook wrapping `validationEngine.js` with `handleFieldChange`, `handleFieldBlur`, `validateAll`, `applyServerError`, and `getFieldAccessibilityProps`. |
| `FrontEnd/src/validation/leaveRequestValidation.js` | Leave Request schema (`leaveRequestValidationSchema`), file validation (`validateMedicalFileList`), backend error mapper (`mapLeaveRequestServerError`), and submit helper (`executeValidatedLeaveRequestSubmit`). |
| `FrontEnd/src/components/FieldError.jsx` & `FieldError.css` | Reusable inline error component (`role="alert"`, `aria-live="polite"`, subtle red icon + message) plus shared `.input-invalid`, `.form-error-banner`, and dropzone invalid styles. |
| `FrontEnd/src/components/CustomDatePicker.jsx` & `CustomSelect.jsx` | Extended with optional `id`, `error`, `onBlur`, and `ariaDescribedBy` props for red border styling and accessibility. |

---

## 3. Validation Lifecycle

```text
Initial Open  ──▶  errors: {}, touched: {}, formError: null (no red indicators)
     │
     ▼
Field Change  ──▶  applyFieldChange()
                   • Marks field touched
                   • Clears stale server error on this field and formError banner
                   • Validates this field immediately
                   • Revalidates dependent fields that are touched, populated, or already errored
     │
     ▼
Field Blur    ──▶  applyFieldBlur()
                   • Marks field touched
                   • Validates field (shows required error if left empty)
                   • Revalidates touched/populated dependents
     │
     ▼
Form Submit   ──▶  validateAll() / applyFormSubmit()
                   • Marks all schema fields touched and validates every field
                   • If invalid: blocks API request and displays all inline errors
                   • If valid: calls API
     │
     ▼
Server Error  ──▶  applyServerError() / mapBackendErrors()
                   • Maps ASP.NET Core ValidationProblemDetails (`errors`) & ApiError (`message`)
                   • Renders field-specific backend errors under the exact fields
                   • Renders request-wide errors (e.g., overlap, leave balance) in `.form-error-banner`
```

### Change vs. Blur Behavior

- **On change**: Immediately validates the modified field. If the user fixes an invalid value, the error disappears immediately without waiting for blur or submit.
- **On blur**: Validates the field when focus leaves the control (including clicking outside or pressing `Escape` on `CustomDatePicker` and `CustomSelect`). Existing errors remain visible until the user corrects the value.

### Cross-Field Validation

Fields declare dependencies via `dependents` in the schema. In `leaveRequestValidationSchema`:

- `startDate` declares `dependents: ['endDate']`.
- `endDate` declares `dependents: ['startDate']`.
- `transactionTypesID` declares `dependents: ['medicalDocuments']`.

When `startDate` changes:

1. `startDate` is validated immediately.
2. `endDate` is revalidated **only if** `endDate` is already touched, already has a value, or already had an error. If the user just selected `startDate` on a fresh form and has not picked `endDate` yet, `endDate` is **not** prematurely flagged as `"End date is required."`.
3. If `endDate` already has a value earlier than the new `startDate`, `"End date must be on or after start date."` appears immediately beneath `End Date` (never duplicated under `Start Date`).
4. Correcting either `startDate` or `endDate` clears the error automatically.

---

## 4. Leave Request Rules: Frontend-to-Backend Correspondence

Every client-side rule in `FrontEnd/src/validation/leaveRequestValidation.js` mirrors a verified backend rule. No invented business rules were added.

| Field | Frontend Rule (`leaveRequestValidation.js`) | Authoritative Backend Source |
| --- | --- | --- |
| `transactionTypesID` | Required integer in `{1, 2, 3, 5}`; rejects `4` (Bonus Leave) with HR-workflow message. | `CreateTransactionRequestDto` (`[Range(1, int.MaxValue)]`), `TransactionRequestValidator.cs:L22-L25`. |
| `startDate` | Required; strict `YYYY-MM-DD` calendar date; year `2000–2100`. | `TransactionRequestValidation.Validate` (`TransactionDtos.cs:L106-L114`), `TransactionRequestValidator.cs:L15-L18`. |
| `endDate` | Required; strict `YYYY-MM-DD` calendar date; year `2000–2100`; `endDate >= startDate` using timezone-free date-only comparison. | `TransactionRequestValidation.Validate` (`TransactionDtos.cs:L108-L119`), `TransactionRequestValidator.cs:L15-L18`. |
| `substituteEmployeeId` | Optional; if supplied, must be a positive integer (`>= 1`). Active same-department colleague check remains server-side. | `CreateTransactionRequestDto` (`[Range(1, int.MaxValue)]`), `TransactionRequestValidator.cs:L27-L35`. |
| `leaveRationale` | Required non-whitespace text, length `1..500`. | `CreateTransactionRequestDto` (`[Required(AllowEmptyStrings = false)]`, `[StringLength(500, MinimumLength = 1)]`), `TransactionRequestValidator.cs:L19-L20`. |
| `medicalDocuments` | Required for Sick Leave (`transactionTypesID === 1`, unless existing docs exist in edit mode); forbidden for non-sick leave; max `5` files; each `1 byte–10 MB`; safe filename `<= 255` chars without control characters; allowed extensions `.pdf`, `.jpg`, `.jpeg`, `.png`, `.doc`, `.docx`. Magic-byte MIME verification remains server-side. | `TransactionService.cs:L141-L147`, `MedicalFileValidator.cs:L10-L67`. |
| Request-wide checks (server-only) | Not duplicated client-side; mapped to `.form-error-banner` if rejected by the API. | `TransactionRequestValidator.cs:L51-L77` (cross-year available leave balance). |
| Active request overlap (async preflight + server authority) | Debounced (`300 ms`) read-only check via `POST /api/transactions/check-overlap` whenever both dates are locally valid; renders `"Request overlaps an existing active request"` directly beneath `End Date` before Submit; excludes the current editable request in Edit mode; server overlap rejections on Create/Update also map to `endDate`. | `TransactionRequestValidator.HasActiveOverlapAsync` (`TransactionRequestValidator.cs:L15-L34`), `TransactionService.CheckOverlapAsync` (`TransactionService.cs:L49-L77`), `TransactionsController.CheckOverlap` (`TransactionsController.cs:L24-L42`). |

### Server-Dependent Overlap Checking (Phase 2–5)

Because overlap detection depends on active leave records stored in the database, `RequestForm` pairs local Early Validation with a narrowly scoped, read-only availability endpoint:

#### Availability Endpoint Contract

- **Route:** `POST /api/transactions/check-overlap` (authenticated via `BearerSessionHandler`, `Board` forbidden to match `CreateTransaction`)
- **Request:**
  ```json
  {
    "startDate": "2026-12-20",
    "endDate": "2026-12-22",
    "excludeTransactionId": null
  }
  ```
- **Response (`200 OK`):**
  ```json
  {
    "hasOverlap": true,
    "message": "Request overlaps an existing active request"
  }
  ```
- **Shared Overlap Semantics:** `TransactionRequestValidator.HasActiveOverlapAsync` is used by **both** `CheckOverlapAsync` and `ValidateAsync`. It checks the authenticated employee's own requests (`User.EmployeeId()`) with active statuses (`Pending = 1`, `PendingHR = 2`, `ApprovedByHR = 3`) using inclusive date-only boundaries (`t.StartDate < end.Date.AddDays(1) && t.EndDate >= start.Date`). Rejected and cancelled requests never trigger overlaps, and adjacent dates (e.g., `Dec 12` followed by `Dec 13`) do not overlap.
- **Edit-Request Exclusion:** When `excludeTransactionId` is supplied in Edit mode, `TransactionService.CheckOverlapAsync` verifies that the target transaction exists, belongs to the authenticated employee, and is editable (`_stateMachine.CanEdit` — `Pending` only) before excluding it. Another employee's request ID or a non-editable request ID is ignored rather than allowed to bypass overlap checks.
- **Debouncing, Cancellation, and Stale-Response Protection:** `createOverlapChecker` (`FrontEnd/src/validation/leaveOverlapCheck.js`) debounces date changes (`300 ms`), skips the API whenever local date validation fails (`endDate < startDate`, empty, or out-of-range), aborts in-flight HTTP requests via `AbortController`, and tracks a monotonic request sequence + date-range key so late responses from older selections can never overwrite newer state. If the availability endpoint fails (network/5xx), stale results are cleared without falsely marking the range available or displaying an unconfirmed overlap error.
- **Final Server Authority:** `POST /api/transactions` and `PUT /api/transactions/{id}` continue to execute `TransactionRequestValidator.ValidateAsync` under an exclusive employee request lock (`sp_getapplock`). If a conflicting request is created concurrently between preflight and submit, the backend still rejects the write and `mapLeaveRequestServerError` maps `"Request overlaps an existing active request"` directly beneath `End Date`.
- **Reusing This Pattern:** Other forms that require server-backed field validation (such as unique employee codes) can follow the same pattern: a pure debounced checker module (`AbortController` + monotonic sequence counter), `revalidateField` from `useEarlyValidation`, and authoritative server-side revalidation mapped back to the same field via `applyServerError`.

### Policy Note on Past Leave Dates

Inspection of `RMS-BACKEND/DTOs/TransactionDtos.cs` (`L102-L121`) and `RMS-BACKEND/Services/TransactionRequestValidator.cs` (`L15-L18`) confirms that **the current RMS backend does not prohibit past leave start dates** within the supported `2000–2100` year range (allowing retroactive sick or annual leave entries).

Accordingly:

- `leaveRequestValidationSchema` enforces the exact backend bounds (`2000–2100`, valid calendar date, `endDate >= startDate`) and does **not** reject yesterday as a `startDate`.
- Selecting yesterday as `endDate` when `startDate` is today **is** rejected immediately (`"End date must be on or after start date."`).
- If a future form or future backend policy prohibits past dates (or future dates, such as `EmployeesController.cs:L369` for `DateOfEmployment`), reuse `createDateOnlyValidator({ disallowPast: true })` or `createDateOnlyValidator({ disallowFuture: true })` from `FrontEnd/src/validation/dateValidation.js`.

---

## 5. Practical Example from the Actual Implementation

### Schema Definition (`FrontEnd/src/validation/leaveRequestValidation.js`)

```js
startDate: {
    dependents: ['endDate'],
    validate: (value) => {
        if (value === null || value === undefined || String(value).trim() === '') {
            return 'Start date is required.';
        }
        const parsed = parseStrictDateOnly(value);
        if (!parsed) {
            return 'Start date must be a valid date.';
        }
        if (!isDateInYearRange(parsed, BACKEND_MIN_YEAR, BACKEND_MAX_YEAR)) {
            return 'Start date is outside the supported range.';
        }
        return null;
    },
},
```

### Connecting the Hook and UI (`FrontEnd/src/components/RequestForm.jsx`)

```jsx
const {
    formError,
    handleFieldChange,
    handleFieldBlur,
    validateAll,
    applyServerError,
    getFieldAccessibilityProps,
} = useEarlyValidation(leaveRequestValidationSchema);

const startDateA11y = getFieldAccessibilityProps('startDate', 'request-start-date-error');

// Inside JSX:
<div className="form-group">
    <CustomDatePicker
        id="request-start-date"
        label="Start Date *"
        value={formData.startDate}
        onChange={(val) => handleCustomChange('startDate', val)}
        onBlur={() => handleBlur('startDate')}
        error={startDateA11y.error}
        ariaDescribedBy={startDateA11y.ariaDescribedBy}
    />
    <FieldError id={startDateA11y.errorId} error={startDateA11y.error} />
</div>
```

### Handling Submit and Backend Errors (`FrontEnd/src/components/RequestForm.jsx`)

```jsx
const handleSubmit = async (e) => {
    e.preventDefault();

    const validationValues = buildValidationValues();
    const { isValid } = validateAll(validationValues, getValidationContext());
    if (!isValid) {
        return;
    }

    setSubmitting(true);
    try {
        await onSubmit(submitData);
    } catch (error) {
        applyServerError(error, mapLeaveRequestServerError, validationValues);
    } finally {
        setSubmitting(false);
    }
};
```

---

## 6. How to Add Early Validation to Another Form

1. **Create a schema module** in `FrontEnd/src/validation/<formName>Validation.js` exporting:
   - `<formName>ValidationSchema` (`{ fields: { ... } }`), mirroring only verified backend rules.
   - `map<FormName>ServerError(error, values)` using `mapBackendErrors(...)` from `validationEngine.js`.
2. **Use the hook** in your form component:
   - Call `useEarlyValidation(<formName>ValidationSchema)`.
   - Add `noValidate` to `<form>` so inline validation renders consistently across browsers.
3. **Wire each field**:
   - Pass the updated full form object to `handleFieldChange(fieldName, nextValues, context)` inside your change handler.
   - Call `handleFieldBlur(fieldName, currentValues, context)` on blur.
   - Obtain accessibility props via `getFieldAccessibilityProps(fieldName, '<field>-error')`.
   - Apply `.input-invalid` (or pass `error` to `CustomDatePicker` / `CustomSelect`) and render `<FieldError id={a11y.errorId} error={a11y.error} />` directly below the control.
4. **Propagate API errors to the form**:
   - In `handleSubmit`, run `validateAll(values, context)` first; return early if `!isValid`.
   - Let parent `onSubmit` handlers throw API errors back to the form so `applyServerError(error, mapper, values)` can render field-level errors inline and unmapped errors in `.form-error-banner`.

---

## 7. Displaying Backend Validation Errors

`mapBackendErrors` in `FrontEnd/src/validation/validationEngine.js` supports both RMS backend error formats:

1. **ASP.NET Core `ValidationProblemDetails`** (`HTTP 400` with `response.data.errors`):
   - Keys such as `StartDate`, `EndDate`, `LeaveRationale`, or `$.startDate` are normalized case-insensitively and mapped through `fieldMap` onto the matching frontend field.
2. **RMS `ApiError.Map` `BadRequest`** (`HTTP 400` with `response.data.message`):
   - Checked against `messageMatchers` to attach field-specific business errors (such as `"Request overlaps an existing active request"` beneath `End Date` or `"Substitute must be an active colleague in the same department"` beneath `Substitute Employee`) directly under the corresponding field.
   - Request-wide errors that do not belong to a single field (such as `"Insufficient available leave balance"`) are placed in `formError` and shown in `.form-error-banner`.

As soon as the user edits an errored field, `applyFieldChange` clears that field's stale server error and clears `formError`.

---

## 8. Writing Tests for a New Validated Form

RMS frontend tests use Node's built-in test runner (`npm test` → `node --test src/**/*.test.js`). Because `validationEngine.js` and schema modules are pure ES modules, you can test the entire lifecycle without browser/DOM overhead:

```js
import test from 'node:test';
import assert from 'node:assert/strict';
import {
    createInitialValidationState,
    applyFieldChange,
    getFieldError,
} from './validationEngine.js';
import {
    leaveRequestValidationSchema,
    executeValidatedLeaveRequestSubmit,
} from './leaveRequestValidation.js';

test('changing Start Date revalidates End Date immediately', () => {
    let state = createInitialValidationState();
    let values = { transactionTypesID: 2, startDate: '2026-12-12', endDate: '2026-12-14', leaveRationale: 'Trip', medicalDocuments: [] };

    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', values);
    state = applyFieldChange(state, leaveRequestValidationSchema, 'endDate', values);
    assert.equal(getFieldError(state, 'endDate'), null);

    values = { ...values, startDate: '2026-12-20' };
    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', values);
    assert.equal(getFieldError(state, 'endDate'), 'End date must be on or after start date.');
});
```

Run tests, linting, and production build from `FrontEnd/`:

```powershell
npm test
npm run lint
npm run build
```
