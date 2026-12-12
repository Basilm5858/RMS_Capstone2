import test from 'node:test';
import assert from 'node:assert/strict';
import {
    createInitialValidationState,
    applyFieldChange,
    applyFieldBlur,
    getFieldError,
} from './validationEngine.js';
import {
    SICK_LEAVE_TYPE_ID,
    BONUS_LEAVE_TYPE_ID,
    MAX_RATIONALE_LENGTH,
    MAX_MEDICAL_FILE_BYTES,
    leaveRequestValidationSchema,
    validateMedicalFileList,
    mapLeaveRequestServerError,
    executeValidatedLeaveRequestSubmit,
} from './leaveRequestValidation.js';

const baseCreateForm = () => ({
    transactionTypesID: 2, // Annual Leave
    startDate: '',
    endDate: '',
    substituteEmployeeId: '',
    leaveRationale: '',
    medicalDocuments: [],
});

// ── Field Behavior ────────────────────────────────────────────────────────────

test('1. no validation errors appear when the leave request form first opens', () => {
    const state = createInitialValidationState();
    for (const field of Object.keys(leaveRequestValidationSchema.fields)) {
        assert.equal(getFieldError(state, field), null);
    }
    assert.equal(state.formError, null);
});

test('2 & 3. invalid Start Date shows an inline error immediately on change and valid Start Date clears it', () => {
    let state = createInitialValidationState();
    const values = baseCreateForm();

    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', {
        ...values,
        startDate: '1999-12-31',
    });
    assert.equal(getFieldError(state, 'startDate'), 'Start date is outside the supported range.');

    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', {
        ...values,
        startDate: '2026-02-30',
    });
    assert.equal(getFieldError(state, 'startDate'), 'Start date must be a valid date.');

    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', {
        ...values,
        startDate: '2026-12-12',
    });
    assert.equal(getFieldError(state, 'startDate'), null);
});

test('4 & 5. empty required fields and invalid values show exact inline messages after interaction', () => {
    let state = createInitialValidationState();
    const values = baseCreateForm();

    // Blur empty required fields
    state = applyFieldBlur(state, leaveRequestValidationSchema, 'startDate', values);
    state = applyFieldBlur(state, leaveRequestValidationSchema, 'endDate', values);
    state = applyFieldBlur(state, leaveRequestValidationSchema, 'leaveRationale', values);

    assert.equal(getFieldError(state, 'startDate'), 'Start date is required.');
    assert.equal(getFieldError(state, 'endDate'), 'End date is required.');
    assert.equal(getFieldError(state, 'leaveRationale'), 'A reason of at most 500 characters is required.');

    // Whitespace-only rationale & > 500 chars rationale
    state = applyFieldChange(state, leaveRequestValidationSchema, 'leaveRationale', {
        ...values,
        leaveRationale: '   \t\n  ',
    });
    assert.equal(getFieldError(state, 'leaveRationale'), 'A reason of at most 500 characters is required.');

    state = applyFieldChange(state, leaveRequestValidationSchema, 'leaveRationale', {
        ...values,
        leaveRationale: 'x'.repeat(MAX_RATIONALE_LENGTH + 1),
    });
    assert.equal(getFieldError(state, 'leaveRationale'), 'A reason of at most 500 characters is required.');

    // Exactly 500 chars is accepted (matches backend [StringLength(500, MinimumLength = 1)])
    state = applyFieldChange(state, leaveRequestValidationSchema, 'leaveRationale', {
        ...values,
        leaveRationale: 'x'.repeat(MAX_RATIONALE_LENGTH),
    });
    assert.equal(getFieldError(state, 'leaveRationale'), null);

    // Bonus leave cannot be self-requested
    state = applyFieldChange(state, leaveRequestValidationSchema, 'transactionTypesID', {
        ...values,
        transactionTypesID: BONUS_LEAVE_TYPE_ID,
    });
    assert.equal(
        getFieldError(state, 'transactionTypesID'),
        'Bonus leave must be granted through an authorized HR workflow and cannot be self-requested.'
    );
});

// ── Cross-Field Behavior ──────────────────────────────────────────────────────

test('6 & 7. End Date before Start Date shows an error on End Date only and correcting End Date clears it', () => {
    let state = createInitialValidationState();
    const values = { ...baseCreateForm(), startDate: '2026-12-12' };

    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', values);
    assert.equal(getFieldError(state, 'startDate'), null);
    assert.equal(getFieldError(state, 'endDate'), null);

    // User selects End Date earlier than Start Date (yesterday vs today)
    state = applyFieldChange(state, leaveRequestValidationSchema, 'endDate', {
        ...values,
        endDate: '2026-12-11',
    });
    assert.equal(getFieldError(state, 'endDate'), 'End date must be on or after start date.');
    assert.equal(getFieldError(state, 'startDate'), null, 'must not duplicate error onto startDate');

    // User corrects End Date to equal Start Date
    state = applyFieldChange(state, leaveRequestValidationSchema, 'endDate', {
        ...values,
        endDate: '2026-12-12',
    });
    assert.equal(getFieldError(state, 'endDate'), null);
});

test('8. changing Start Date after entering End Date revalidates End Date immediately', () => {
    let state = createInitialValidationState();
    let values = { ...baseCreateForm(), startDate: '2026-12-12', endDate: '2026-12-14' };

    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', values);
    state = applyFieldChange(state, leaveRequestValidationSchema, 'endDate', values);
    assert.equal(getFieldError(state, 'endDate'), null);

    // Move Start Date past End Date
    values = { ...values, startDate: '2026-12-20' };
    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', values);
    assert.equal(getFieldError(state, 'startDate'), null);
    assert.equal(getFieldError(state, 'endDate'), 'End date must be on or after start date.');

    // Move Start Date back before End Date -> clears End Date error
    values = { ...values, startDate: '2026-12-14' };
    state = applyFieldChange(state, leaveRequestValidationSchema, 'startDate', values);
    assert.equal(getFieldError(state, 'endDate'), null);
});

test('9. Sick Leave medical document rules enforce required file, count, size, filename, and extension', () => {
    const validPdf = { name: 'report.pdf', size: 2048 };
    const oversized = { name: 'huge.pdf', size: MAX_MEDICAL_FILE_BYTES + 1 };
    const zeroByte = { name: 'empty.pdf', size: 0 };
    const unsupported = { name: 'script.exe', size: 100 };
    const badName = { name: 'bad\u0000name.pdf', size: 100 };

    assert.equal(validateMedicalFileList([validPdf]), null);
    assert.equal(validateMedicalFileList([oversized]), 'Each medical document must be between 1 byte and 10 MB.');
    assert.equal(validateMedicalFileList([zeroByte]), 'Each medical document must be between 1 byte and 10 MB.');
    assert.equal(
        validateMedicalFileList([unsupported]),
        'Unsupported medical document type. Allowed formats: PDF, JPG, PNG, DOC, DOCX.'
    );
    assert.equal(validateMedicalFileList([badName]), 'Invalid medical document filename.');
    assert.equal(
        validateMedicalFileList([validPdf, validPdf, validPdf, validPdf, validPdf, validPdf]),
        'At most 5 medical documents are permitted per request.'
    );

    // Removing the last file on Sick Leave immediately reports missing document
    const state = applyFieldChange(
        createInitialValidationState(),
        leaveRequestValidationSchema,
        'medicalDocuments',
        { ...baseCreateForm(), transactionTypesID: SICK_LEAVE_TYPE_ID, medicalDocuments: [] }
    );
    assert.equal(getFieldError(state, 'medicalDocuments'), 'Sick leave requires a medical document.');
});

// ── Submit Behavior & Backend Error Mapping ──────────────────────────────────

test('10 & 11. submit validates the complete form and blocks API calls when invalid', async () => {
    let apiCalls = 0;
    const result = await executeValidatedLeaveRequestSubmit({
        state: createInitialValidationState(),
        values: {
            ...baseCreateForm(),
            transactionTypesID: SICK_LEAVE_TYPE_ID,
            startDate: '2026-12-15',
            endDate: '2026-12-10',
            leaveRationale: '   ',
            medicalDocuments: [],
        },
        submitRequest: async () => {
            apiCalls += 1;
            return { id: 99 };
        },
    });

    assert.equal(result.submitted, false);
    assert.equal(apiCalls, 0);
    assert.equal(getFieldError(result.state, 'endDate'), 'End date must be on or after start date.');
    assert.equal(getFieldError(result.state, 'leaveRationale'), 'A reason of at most 500 characters is required.');
    assert.equal(getFieldError(result.state, 'medicalDocuments'), 'Sick leave requires a medical document.');
});

test('12. valid form data submits successfully and invokes the API', async () => {
    const received = [];
    const payload = {
        transactionTypesID: 2,
        startDate: '2026-12-12',
        endDate: '2026-12-14',
        substituteEmployeeId: 7,
        leaveRationale: 'Family vacation',
        medicalDocuments: [],
    };

    const result = await executeValidatedLeaveRequestSubmit({
        state: createInitialValidationState(),
        values: payload,
        submitRequest: async (data) => {
            received.push(data);
            return { id: 42 };
        },
    });

    assert.equal(result.submitted, true);
    assert.deepEqual(result.response, { id: 42 });
    assert.equal(received.length, 1);
    assert.deepEqual(received[0], payload);
});

test('13. server-side validation errors map onto the appropriate fields or inline form banner', async () => {
    const validPayload = {
        transactionTypesID: 2,
        startDate: '2026-12-12',
        endDate: '2026-12-14',
        substituteEmployeeId: 99,
        leaveRationale: 'Valid reason',
        medicalDocuments: [],
    };

    // Case A: ASP.NET Core ValidationProblemDetails with per-field errors
    const problemDetailsResult = await executeValidatedLeaveRequestSubmit({
        state: createInitialValidationState(),
        values: validPayload,
        submitRequest: async () => {
            throw {
                response: {
                    status: 400,
                    data: {
                        title: 'One or more validation errors occurred.',
                        errors: {
                            StartDate: ['Start date is outside the supported range.'],
                            EndDate: ['End date must be on or after start date.'],
                            LeaveRationale: ['The LeaveRationale field is required.'],
                        },
                    },
                },
            };
        },
    });

    assert.equal(problemDetailsResult.submitted, false);
    assert.equal(getFieldError(problemDetailsResult.state, 'startDate'), 'Start date is outside the supported range.');
    assert.equal(getFieldError(problemDetailsResult.state, 'endDate'), 'End date must be on or after start date.');
    assert.equal(getFieldError(problemDetailsResult.state, 'leaveRationale'), 'The LeaveRationale field is required.');
    assert.equal(problemDetailsResult.state.formError, null);

    // Case B: RMS ApiError.Map field-level message (substitute)
    const substituteResult = await executeValidatedLeaveRequestSubmit({
        state: createInitialValidationState(),
        values: validPayload,
        submitRequest: async () => {
            throw {
                response: {
                    status: 400,
                    data: { message: 'Substitute must be an active colleague in the same department' },
                },
            };
        },
    });

    assert.equal(
        getFieldError(substituteResult.state, 'substituteEmployeeId'),
        'Substitute must be an active colleague in the same department'
    );
    assert.equal(substituteResult.state.formError, null);

    // Case C: RMS ApiError.Map business-rule error spanning the whole request (balance/overlap)
    const balanceMapped = mapLeaveRequestServerError({
        response: { status: 400, data: { message: 'Insufficient available leave balance' } },
    }, validPayload);
    assert.deepEqual(balanceMapped, {
        fieldErrors: {},
        formError: 'Insufficient available leave balance',
    });

    const overlapMapped = mapLeaveRequestServerError({
        response: { status: 400, data: { message: 'Request overlaps an existing active request' } },
    }, validPayload);
    assert.deepEqual(overlapMapped, {
        fieldErrors: { endDate: 'Request overlaps an existing active request' },
        formError: null,
    });
});

// ── Date Edge Cases Matching Backend Policy ──────────────────────────────────

test('14, 15, 17. current date, yesterday, and 2000-2100 boundary cases match actual RMS backend rules', () => {
    const base = baseCreateForm();

    // Today as StartDate and EndDate: valid
    let state = applyFieldChange(createInitialValidationState(), leaveRequestValidationSchema, 'startDate', {
        ...base,
        startDate: '2026-12-12',
        endDate: '2026-12-12',
    });
    assert.equal(getFieldError(state, 'startDate'), null);
    assert.equal(getFieldError(state, 'endDate'), null);

    // Yesterday as StartDate (retroactive leave within 2000-2100): allowed by backend
    // (TransactionDtos.cs / TransactionRequestValidator.cs do not forbid past dates)
    state = applyFieldChange(createInitialValidationState(), leaveRequestValidationSchema, 'startDate', {
        ...base,
        startDate: '2026-12-11',
        endDate: '2026-12-12',
    });
    assert.equal(getFieldError(state, 'startDate'), null);
    assert.equal(getFieldError(state, 'endDate'), null);

    // Backend boundary years: 2000-01-01 and 2100-12-31 accepted; 1999-12-31 and 2101-01-01 rejected
    state = applyFieldChange(createInitialValidationState(), leaveRequestValidationSchema, 'startDate', {
        ...base,
        startDate: '2000-01-01',
    });
    assert.equal(getFieldError(state, 'startDate'), null);

    state = applyFieldChange(createInitialValidationState(), leaveRequestValidationSchema, 'endDate', {
        ...base,
        startDate: '2000-01-01',
        endDate: '2100-12-31',
    });
    assert.equal(getFieldError(state, 'endDate'), null);

    state = applyFieldChange(createInitialValidationState(), leaveRequestValidationSchema, 'startDate', {
        ...base,
        startDate: '1999-12-31',
    });
    assert.equal(getFieldError(state, 'startDate'), 'Start date is outside the supported range.');

    state = applyFieldChange(createInitialValidationState(), leaveRequestValidationSchema, 'endDate', {
        ...base,
        startDate: '2026-12-12',
        endDate: '2101-01-01',
    });
    assert.equal(getFieldError(state, 'endDate'), 'End date is outside the supported range.');
});
