import test from 'node:test';
import assert from 'node:assert/strict';
import {
    createInitialValidationState,
    applyFieldChange,
    applyFieldBlur,
    applyFormSubmit,
    applyServerValidationErrors,
    clearFieldsValidation,
    setFieldClientError,
    getFieldError,
    mapBackendErrors,
} from './validationEngine.js';

const sampleSchema = {
    fields: {
        from: {
            dependents: ['to'],
            validate: (value) => (!value ? 'From is required.' : null),
        },
        to: {
            dependents: ['from'],
            validate: (value, values) => {
                if (!value) return 'To is required.';
                if (values.from && value < values.from) return 'To must be on or after From.';
                return null;
            },
        },
    },
};

test('initial state has no errors and no touched fields', () => {
    const state = createInitialValidationState();
    assert.deepEqual(state.errors, {});
    assert.deepEqual(state.touched, {});
    assert.deepEqual(state.serverErrors, {});
    assert.equal(state.formError, null);
});

test('field change validates immediately and does not prematurely flag untouched empty dependent fields', () => {
    const initial = createInitialValidationState();
    const afterFrom = applyFieldChange(initial, sampleSchema, 'from', { from: '2026-12-15', to: '' });

    assert.equal(getFieldError(afterFrom, 'from'), null);
    assert.equal(getFieldError(afterFrom, 'to'), null);
    assert.equal(afterFrom.touched.from, true);
    assert.equal(Boolean(afterFrom.touched.to), false);
});

test('changing a field revalidates populated dependent fields and clears stale errors on fix', () => {
    let state = createInitialValidationState();
    state = applyFieldChange(state, sampleSchema, 'from', { from: '2026-12-15', to: '' });
    state = applyFieldChange(state, sampleSchema, 'to', { from: '2026-12-15', to: '2026-12-10' });
    assert.equal(getFieldError(state, 'to'), 'To must be on or after From.');
    assert.equal(getFieldError(state, 'from'), null);

    // Changing `from` to be earlier than `to` clears the `to` error automatically.
    state = applyFieldChange(state, sampleSchema, 'from', { from: '2026-12-08', to: '2026-12-10' });
    assert.equal(getFieldError(state, 'to'), null);
});

test('blur validates empty required fields and preserves errors until fixed', () => {
    let state = createInitialValidationState();
    state = applyFieldBlur(state, sampleSchema, 'from', { from: '', to: '' });
    assert.equal(getFieldError(state, 'from'), 'From is required.');

    state = applyFieldBlur(state, sampleSchema, 'from', { from: '', to: '' });
    assert.equal(getFieldError(state, 'from'), 'From is required.');

    state = applyFieldChange(state, sampleSchema, 'from', { from: '2026-12-12', to: '' });
    assert.equal(getFieldError(state, 'from'), null);
});

test('submit validates all fields and server error mapping attaches inline field errors', () => {
    const initial = createInitialValidationState();
    const failed = applyFormSubmit(initial, sampleSchema, { from: '', to: '' });
    assert.equal(failed.isValid, false);
    assert.equal(failed.errors.from, 'From is required.');
    assert.equal(failed.errors.to, 'To is required.');

    const mapped = mapBackendErrors(
        {
            response: {
                data: {
                    errors: {
                        '$.From': ['Server rejected From'],
                    },
                },
            },
        },
        { fieldMap: { from: 'from', to: 'to' } }
    );
    assert.deepEqual(mapped, {
        fieldErrors: { from: 'Server rejected From' },
        formError: null,
    });

    const withServer = applyServerValidationErrors(createInitialValidationState(), mapped);
    assert.equal(getFieldError(withServer, 'from'), 'Server rejected From');

    // Editing the field clears its stale server error.
    const cleared = applyFieldChange(withServer, sampleSchema, 'from', { from: '2026-12-12', to: '' });
    assert.equal(getFieldError(cleared, 'from'), null);
});

test('setFieldClientError and clearFieldsValidation update targeted fields cleanly', () => {
    let state = createInitialValidationState();
    state = setFieldClientError(state, 'to', 'Custom inline error');
    assert.equal(getFieldError(state, 'to'), 'Custom inline error');

    state = clearFieldsValidation(state, ['to']);
    assert.equal(getFieldError(state, 'to'), null);
    assert.equal(Boolean(state.touched.to), false);
});
