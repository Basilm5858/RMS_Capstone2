import { useState, useCallback, useMemo } from 'react';
import {
    createInitialValidationState,
    applyFieldChange,
    applyFieldBlur,
    applyFormSubmit,
    applyServerValidationErrors,
    clearFieldsValidation,
    revalidateFieldState,
    setFieldClientError,
    validateForm,
    getFieldError,
    getMergedErrors,
} from './validationEngine';

/**
 * Reusable React hook implementing Early Validation:
 * - Clean initial state (no errors when the form first opens).
 * - Immediate validation on field change, plus dependent cross-field revalidation.
 * - Validation on blur.
 * - Full-form validation on submit before triggering API requests.
 * - Server-side validation error mapping back to individual fields.
 */
export const useEarlyValidation = (schema) => {
    const [state, setState] = useState(createInitialValidationState);

    const errors = useMemo(() => getMergedErrors(state), [state]);

    const getError = useCallback(
        (fieldName) => getFieldError(state, fieldName),
        [state]
    );

    const hasError = useCallback(
        (fieldName) => Boolean(getFieldError(state, fieldName)),
        [state]
    );

    const handleFieldChange = useCallback(
        (fieldName, nextValues, context = {}) => {
            setState((prev) => applyFieldChange(prev, schema, fieldName, nextValues, context));
        },
        [schema]
    );

    const handleFieldBlur = useCallback(
        (fieldName, values, context = {}) => {
            setState((prev) => applyFieldBlur(prev, schema, fieldName, values, context));
        },
        [schema]
    );

    const validateAll = useCallback(
        (values, context = {}) => {
            const { isValid, errors: nextErrors } = validateForm(schema, values, context);
            setState((prev) => applyFormSubmit(prev, schema, values, context).state);
            return { isValid, errors: nextErrors };
        },
        [schema]
    );

    const revalidateField = useCallback(
        (fieldName, values, context = {}) => {
            setState((prev) => revalidateFieldState(prev, schema, fieldName, values, context));
        },
        [schema]
    );

    const setClientError = useCallback((fieldName, message) => {
        setState((prev) => setFieldClientError(prev, fieldName, message));
    }, []);

    const clearFields = useCallback((fieldNames) => {
        setState((prev) => clearFieldsValidation(prev, fieldNames));
    }, []);

    const applyServerError = useCallback((error, mapper, values = {}) => {
        const mapped = mapper(error, values);
        setState((prev) => applyServerValidationErrors(prev, mapped));
        return mapped;
    }, []);

    const resetValidation = useCallback(() => {
        setState(createInitialValidationState());
    }, []);

    const getFieldAccessibilityProps = useCallback(
        (fieldName, errorId) => {
            const error = getFieldError(state, fieldName);
            return {
                error,
                errorId,
                ariaInvalid: Boolean(error),
                ariaDescribedBy: error ? errorId : undefined,
            };
        },
        [state]
    );

    return {
        state,
        errors,
        touched: state.touched,
        formError: state.formError,
        getError,
        hasError,
        handleFieldChange,
        handleFieldBlur,
        validateAll,
        revalidateField,
        setClientError,
        clearFields,
        applyServerError,
        resetValidation,
        getFieldAccessibilityProps,
    };
};

export default useEarlyValidation;
