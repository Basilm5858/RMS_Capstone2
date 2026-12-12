export const BACKEND_MIN_YEAR = 2000;
export const BACKEND_MAX_YEAR = 2100;

const ISO_DATE_ONLY_PATTERN = /^(\d{4})-(\d{2})-(\d{2})$/;

/**
 * Strictly parses a YYYY-MM-DD date-only string (or local Date instance) into a
 * timezone-free { year, month, day } tuple. Rejects invalid calendar dates
 * such as 2026-02-30 without using UTC Date parsing.
 */
export const parseStrictDateOnly = (value) => {
    if (value instanceof Date) {
        if (Number.isNaN(value.getTime())) return null;
        return {
            year: value.getFullYear(),
            month: value.getMonth() + 1,
            day: value.getDate(),
        };
    }

    if (typeof value !== 'string') return null;
    const trimmed = value.trim();
    const match = ISO_DATE_ONLY_PATTERN.exec(trimmed);
    if (!match) return null;

    const year = Number(match[1]);
    const month = Number(match[2]);
    const day = Number(match[3]);

    if (month < 1 || month > 12 || day < 1 || day > 31) return null;

    // Construct via setFullYear so years 0000-0099 are not shifted to 1900-1999.
    const probe = new Date(2000, 0, 1);
    probe.setFullYear(year, month - 1, day);
    if (
        probe.getFullYear() !== year ||
        probe.getMonth() !== month - 1 ||
        probe.getDate() !== day
    ) {
        return null;
    }

    return { year, month, day };
};

/**
 * Formats a { year, month, day } tuple as YYYY-MM-DD.
 */
export const formatDateOnlyParts = ({ year, month, day }) =>
    `${String(year).padStart(4, '0')}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`;

/**
 * Compares two date-only tuples numerically without timezone conversion or
 * formatted display-string comparison. Returns negative if a < b, 0 if equal,
 * positive if a > b.
 */
export const compareDateOnly = (left, right) => {
    if (left.year !== right.year) return left.year - right.year;
    if (left.month !== right.month) return left.month - right.month;
    return left.day - right.day;
};

/**
 * Returns today's calendar date in local time (matching DateTime.Today on the
 * backend and CustomDatePicker's local calendar). Accepts an injectable Date
 * for deterministic tests.
 */
export const getTodayDateOnly = (now = new Date()) => ({
    year: now.getFullYear(),
    month: now.getMonth() + 1,
    day: now.getDate(),
});

/**
 * Checks whether a date-only tuple falls within the inclusive year range
 * supported by the backend (2000-2100 by default).
 */
export const isDateInYearRange = (
    parts,
    minYear = BACKEND_MIN_YEAR,
    maxYear = BACKEND_MAX_YEAR
) => Boolean(parts) && parts.year >= minYear && parts.year <= maxYear;

/**
 * Returns true if the parsed date-only value is strictly earlier than today's
 * local calendar date. Reusable for future forms whose backend rules disallow
 * past dates.
 */
export const isDateBeforeToday = (parts, now = new Date()) =>
    Boolean(parts) && compareDateOnly(parts, getTodayDateOnly(now)) < 0;

/**
 * Reusable date-only validator factory for forms with configurable bounds.
 */
export const createDateOnlyValidator = ({
    required = true,
    requiredMessage = 'Date is required.',
    invalidMessage = 'Please enter a valid date.',
    minYear = BACKEND_MIN_YEAR,
    maxYear = BACKEND_MAX_YEAR,
    outOfRangeMessage = 'Date is outside the supported range.',
    disallowPast = false,
    pastMessage = 'Date cannot be in the past.',
    disallowFuture = false,
    futureMessage = 'Date cannot be in the future.',
} = {}) => (value, _values, context = {}) => {
    const isEmpty = value === null || value === undefined || String(value).trim() === '';
    if (isEmpty) {
        return required ? requiredMessage : null;
    }

    const parsed = parseStrictDateOnly(value);
    if (!parsed) {
        return invalidMessage;
    }

    if (!isDateInYearRange(parsed, minYear, maxYear)) {
        return outOfRangeMessage;
    }

    const now = context.now instanceof Date ? context.now : new Date();
    const today = getTodayDateOnly(now);

    if (disallowPast && compareDateOnly(parsed, today) < 0) {
        return pastMessage;
    }

    if (disallowFuture && compareDateOnly(parsed, today) > 0) {
        return futureMessage;
    }

    return null;
};
