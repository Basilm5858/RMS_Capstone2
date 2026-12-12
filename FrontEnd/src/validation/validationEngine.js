/**
 * Pure, framework-agnostic validation state machine for reusable Early Validation.
 * Designed so forms get immediate change/blur/cross-field feedback and can be
 * unit-tested directly without DOM dependencies.
 */

export const createInitialValidationState = () => ({
    errors: {},
    touched: {},
    serverErrors: {},
    formError: null,
});

const hasFieldValue = (value) => {
    if (Array.isArray(value)) return value.length > 0;
    if (value === null || value === undefined) return false;
    if (typeof value === 'string') return value.trim().length > 0;
    return true;
};

const withFieldError = (errors, fieldName, message) => {
    const next = { ...errors };
    if (message) {
        next[fieldName] = message;
    } else {
        delete next[fieldName];
    }
    return next;
};

const withoutFields = (record, fieldNames) => {
    const next = { ...record };
    for (const fieldName of fieldNames) {
        delete next[fieldName];
    }
    return next;
};

/**
 * Validates a single field using its schema definition.
 */
export const validateField = (schema, fieldName, values, context = {}) => {
    const definition = schema?.fields?.[fieldName];
    if (!definition || typeof definition.validate !== 'function') {
        return null;
    }
    return definition.validate(values?.[fieldName], values, context) || null;
};

/**
 * Validates all fields defined in the schema.
 */
export const validateForm = (schema, values, context = {}) => {
    const errors = {};
    const fieldNames = Object.keys(schema?.fields || {});

    for (const fieldName of fieldNames) {
        const message = validateField(schema, fieldName, values, context);
        if (message) {
            errors[fieldName] = message;
        }
    }

    return {
        isValid: Object.keys(errors).length === 0,
        errors,
    };
};

/**
 * Returns the active display error for a field. Client-side validation errors
 * take precedence over stale server errors.
 */
export const getFieldError = (state, fieldName) =>
    state?.errors?.[fieldName] || state?.serverErrors?.[fieldName] || null;

/**
 * Computes the merged field-error map for rendering.
 */
export const getMergedErrors = (state) => ({
    ...(state?.serverErrors || {}),
    ...(state?.errors || {}),
});

/**
 * Applies validation when a field's value changes:
 * - Marks the changed field as touched.
 * - Clears any prior server error on the changed field and form-level banner.
 * - Validates the changed field immediately.
 * - Revalidates dependent fields that already have a value, were touched,
 *   or previously had an error (without prematurely flagging untouched empty fields).
 */
export const applyFieldChange = (state, schema, fieldName, nextValues, context = {}) => {
    const definition = schema?.fields?.[fieldName];
    const dependents = definition?.dependents || [];

    const nextTouched = {
        ...state.touched,
        [fieldName]: true,
    };

    let nextErrors = withFieldError(
        state.errors,
        fieldName,
        validateField(schema, fieldName, nextValues, context)
    );

    const clearedServerFields = [fieldName];

    for (const dependent of dependents) {
        const shouldRevalidate =
            Boolean(nextTouched[dependent]) ||
            hasFieldValue(nextValues?.[dependent]) ||
            Boolean(state.errors?.[dependent]) ||
            Boolean(state.serverErrors?.[dependent]);

        if (shouldRevalidate) {
            nextTouched[dependent] = true;
            nextErrors = withFieldError(
                nextErrors,
                dependent,
                validateField(schema, dependent, nextValues, context)
            );
            clearedServerFields.push(dependent);
        }
    }

    return {
        errors: nextErrors,
        touched: nextTouched,
        serverErrors: withoutFields(state.serverErrors, clearedServerFields),
        formError: null,
    };
};

/**
 * Applies validation when focus leaves a field.
 */
export const applyFieldBlur = (state, schema, fieldName, values, context = {}) => {
    const definition = schema?.fields?.[fieldName];
    const dependents = definition?.dependents || [];

    const nextTouched = {
        ...state.touched,
        [fieldName]: true,
    };

    let nextErrors = withFieldError(
        state.errors,
        fieldName,
        validateField(schema, fieldName, values, context)
    );

    for (const dependent of dependents) {
        const shouldRevalidate =
            Boolean(nextTouched[dependent]) ||
            hasFieldValue(values?.[dependent]) ||
            Boolean(state.errors?.[dependent]);

        if (shouldRevalidate) {
            nextErrors = withFieldError(
                nextErrors,
                dependent,
                validateField(schema, dependent, values, context)
            );
        }
    }

    return {
        ...state,
        errors: nextErrors,
        touched: nextTouched,
    };
};

/**
 * Validates the entire form on submit, marks every schema field touched, and
 * clears prior server errors before a new submission attempt.
 */
export const applyFormSubmit = (state, schema, values, context = {}) => {
    const fieldNames = Object.keys(schema?.fields || {});
    const nextTouched = { ...state.touched };
    for (const fieldName of fieldNames) {
        nextTouched[fieldName] = true;
    }

    const { isValid, errors } = validateForm(schema, values, context);

    return {
        isValid,
        errors,
        state: {
            errors,
            touched: nextTouched,
            serverErrors: {},
            formError: null,
        },
    };
};

/**
 * Revalidates a single field (for example, when an async availability check
 * resolves) without clearing unrelated field errors.
 */
export const revalidateFieldState = (state, schema, fieldName, values, context = {}) => {
    const message = validateField(schema, fieldName, values, context);
    return {
        ...state,
        errors: withFieldError(state.errors, fieldName, message),
        touched: message
            ? { ...state.touched, [fieldName]: true }
            : state.touched,
        serverErrors: withoutFields(state.serverErrors, [fieldName]),
    };
};

/**
 * Sets an explicit client-side error on a single field (for example, when an
 * invalid file selection is rejected before adding it to state).
 */
export const setFieldClientError = (state, fieldName, message) => ({
    ...state,
    errors: withFieldError(state.errors, fieldName, message),
    touched: {
        ...state.touched,
        [fieldName]: true,
    },
    serverErrors: withoutFields(state.serverErrors, [fieldName]),
    formError: null,
});

/**
 * Clears validation errors and touched flags for specific fields (e.g., when a
 * conditional section is hidden).
 */
export const clearFieldsValidation = (state, fieldNames) => ({
    ...state,
    errors: withoutFields(state.errors, fieldNames),
    touched: withoutFields(state.touched, fieldNames),
    serverErrors: withoutFields(state.serverErrors, fieldNames),
});

/**
 * Normalizes backend error keys (such as "StartDate" or "$.startDate") for
 * case-insensitive matching against frontend field maps.
 */
const normalizeBackendKey = (key) =>
    String(key || '')
        .replace(/^\$\./, '')
        .replace(/\[.*\]$/, '')
        .trim()
        .toLowerCase();

/**
 * Maps ASP.NET Core ValidationProblemDetails (`response.data.errors`) and RMS
 * ApiError responses (`response.data.message`) onto frontend field errors and a
 * fallback form-level error.
 */
export const mapBackendErrors = (
    error,
    { fieldMap = {}, messageMatchers = [], fallbackMessage = 'Request could not be completed. Please try again.' } = {},
    values = {}
) => {
    const fieldErrors = {};
    const unmappedMessages = [];

    const normalizedMap = {};
    for (const [backendKey, frontendField] of Object.entries(fieldMap)) {
        normalizedMap[normalizeBackendKey(backendKey)] = frontendField;
    }

    const data = error?.response?.data;

    // 1. ASP.NET Core ModelState / ValidationProblemDetails: { errors: { Field: [msg] } }
    if (data && typeof data === 'object' && data.errors && typeof data.errors === 'object') {
        for (const [rawKey, rawMessages] of Object.entries(data.errors)) {
            const messages = Array.isArray(rawMessages) ? rawMessages : [rawMessages];
            const firstMessage = messages.find((m) => typeof m === 'string' && m.trim().length > 0)?.trim();
            if (!firstMessage) continue;

            const mappedField = normalizedMap[normalizeBackendKey(rawKey)];
            if (mappedField) {
                if (!fieldErrors[mappedField]) {
                    fieldErrors[mappedField] = firstMessage;
                }
            } else {
                unmappedMessages.push(firstMessage);
            }
        }
    }

    // 2. RMS ApiError.Map BadRequest / NotFound / 500: { message: "..." }
    const topMessage =
        (typeof data?.message === 'string' && data.message.trim()) ||
        (typeof data === 'string' && data.trim()) ||
        (typeof data?.title === 'string' && Object.keys(fieldErrors).length === 0 && data.title.trim()) ||
        (typeof error?.message === 'string' && Object.keys(fieldErrors).length === 0 && error.message.trim()) ||
        '';

    if (topMessage && Object.keys(fieldErrors).length === 0) {
        let matched = false;
        for (const matcher of messageMatchers) {
            const isMatch = typeof matcher.match === 'function'
                ? matcher.match(topMessage, values)
                : matcher.match.test(topMessage);
            if (!isMatch) continue;

            const targetField = typeof matcher.resolveField === 'function'
                ? matcher.resolveField(topMessage, values)
                : matcher.field;

            if (targetField) {
                fieldErrors[targetField] = topMessage;
                matched = true;
                break;
            }
        }

        if (!matched) {
            unmappedMessages.push(topMessage);
        }
    }

    const hasFieldErrors = Object.keys(fieldErrors).length > 0;
    const formError = unmappedMessages[0] || (!hasFieldErrors ? fallbackMessage : null);

    return {
        fieldErrors,
        formError,
    };
};

/**
 * Applies mapped backend validation errors to the validation state without
 * overwriting client-side errors on unrelated fields.
 */
export const applyServerValidationErrors = (state, mappedResult) => {
    const fieldErrors = mappedResult?.fieldErrors || {};
    const nextTouched = { ...state.touched };
    for (const fieldName of Object.keys(fieldErrors)) {
        nextTouched[fieldName] = true;
    }

    return {
        ...state,
        touched: nextTouched,
        serverErrors: { ...fieldErrors },
        formError: mappedResult?.formError || null,
    };
};
