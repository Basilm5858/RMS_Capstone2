import {
    BACKEND_MIN_YEAR,
    BACKEND_MAX_YEAR,
    parseStrictDateOnly,
    compareDateOnly,
    isDateInYearRange,
} from './dateValidation.js';
import {
    applyFormSubmit,
    applyServerValidationErrors,
    mapBackendErrors,
} from './validationEngine.js';

export const SICK_LEAVE_TYPE_ID = 1;
export const BONUS_LEAVE_TYPE_ID = 4;
export const ALLOWED_LEAVE_TYPE_IDS = new Set([1, 2, 3, 5]);
export const MAX_RATIONALE_LENGTH = 500;
export const MAX_MEDICAL_FILES = 5;
export const MAX_MEDICAL_FILE_BYTES = 10 * 1024 * 1024;
export const ALLOWED_MEDICAL_EXTENSIONS = ['.pdf', '.jpg', '.jpeg', '.png', '.doc', '.docx'];
export const OVERLAP_ERROR_MESSAGE = 'Request overlaps an existing active request';

export const getDateRangeKey = (startDate, endDate, excludeTransactionId = null) =>
    `${String(startDate || '').trim()}|${String(endDate || '').trim()}|${excludeTransactionId ?? ''}`;

/**
 * Returns true only when both startDate and endDate are valid calendar dates
 * within the backend 2000-2100 year range and endDate >= startDate.
 */
export const isDateRangeLocallyValid = (startDate, endDate) => {
    const parsedStart = parseStrictDateOnly(startDate);
    const parsedEnd = parseStrictDateOnly(endDate);
    if (!parsedStart || !parsedEnd) return false;
    if (!isDateInYearRange(parsedStart, BACKEND_MIN_YEAR, BACKEND_MAX_YEAR)) return false;
    if (!isDateInYearRange(parsedEnd, BACKEND_MIN_YEAR, BACKEND_MAX_YEAR)) return false;
    return compareDateOnly(parsedEnd, parsedStart) >= 0;
};

const hasControlCharacters = (text) => {
    for (let i = 0; i < text.length; i += 1) {
        const code = text.charCodeAt(i);
        if (code < 0x20 || code === 0x7f) return true;
    }
    return false;
};

const getFileExtension = (fileName) => {
    const normalized = String(fileName || '').replaceAll('\\', '/').split('/').pop() || '';
    const dotIndex = normalized.lastIndexOf('.');
    return dotIndex >= 0 ? normalized.slice(dotIndex).toLowerCase() : '';
};

/**
 * Validates candidate medical files against MedicalFileValidator.cs rules
 * (count 1-5, size 1 byte to 10 MB, safe filename <= 255 chars, allowed extension).
 */
export const validateMedicalFileList = (files, existingCount = 0) => {
    const list = Array.isArray(files) ? files : [];

    if (list.length + existingCount > MAX_MEDICAL_FILES) {
        return `At most ${MAX_MEDICAL_FILES} medical documents are permitted per request.`;
    }

    for (const file of list) {
        if (!file || typeof file.size !== 'number' || file.size < 1 || file.size > MAX_MEDICAL_FILE_BYTES) {
            return 'Each medical document must be between 1 byte and 10 MB.';
        }

        const rawName = String(file.name || '').replaceAll('\\', '/').split('/').pop() || '';
        if (!rawName.trim() || rawName.length > 255 || hasControlCharacters(rawName)) {
            return 'Invalid medical document filename.';
        }

        const ext = getFileExtension(rawName);
        if (!ALLOWED_MEDICAL_EXTENSIONS.includes(ext)) {
            return 'Unsupported medical document type. Allowed formats: PDF, JPG, PNG, DOC, DOCX.';
        }
    }

    return null;
};

/**
 * Leave Request validation schema mirroring the actual RMS backend rules:
 * - RMS-BACKEND/DTOs/TransactionDtos.cs (CreateTransactionRequestDto & TransactionRequestValidation)
 * - RMS-BACKEND/Services/TransactionRequestValidator.cs
 * - RMS-BACKEND/Services/TransactionService.cs (ValidateMedicalDocuments)
 * - RMS-BACKEND/Services/MedicalFileValidator.cs
 *
 * Policy note: The RMS backend does NOT prohibit past leave start dates within
 * the supported 2000-2100 year range (e.g. retroactive sick/annual leave). This
 * schema therefore enforces the exact backend rules without inventing new ones.
 */
export const leaveRequestValidationSchema = {
    fields: {
        transactionTypesID: {
            dependents: ['medicalDocuments'],
            validate: (value) => {
                const parsed = Number(value);
                if (!Number.isInteger(parsed) || parsed < 1) {
                    return 'Please select a leave type.';
                }
                if (parsed === BONUS_LEAVE_TYPE_ID) {
                    return 'Bonus leave must be granted through an authorized HR workflow and cannot be self-requested.';
                }
                if (!ALLOWED_LEAVE_TYPE_IDS.has(parsed)) {
                    return 'Unknown leave type.';
                }
                return null;
            },
        },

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

        endDate: {
            dependents: ['startDate'],
            validate: (value, values, context = {}) => {
                if (value === null || value === undefined || String(value).trim() === '') {
                    return 'End date is required.';
                }
                const parsedEnd = parseStrictDateOnly(value);
                if (!parsedEnd) {
                    return 'End date must be a valid date.';
                }
                if (!isDateInYearRange(parsedEnd, BACKEND_MIN_YEAR, BACKEND_MAX_YEAR)) {
                    return 'End date is outside the supported range.';
                }
                const parsedStart = parseStrictDateOnly(values?.startDate);
                if (parsedStart && compareDateOnly(parsedEnd, parsedStart) < 0) {
                    return 'End date must be on or after start date.';
                }
                const overlapState = context?.overlapState;
                if (
                    overlapState?.status === 'overlap' &&
                    overlapState.rangeKey === getDateRangeKey(
                        values?.startDate,
                        value,
                        context?.excludeTransactionId ?? null
                    )
                ) {
                    return overlapState.message || OVERLAP_ERROR_MESSAGE;
                }
                return null;
            },
        },

        substituteEmployeeId: {
            validate: (value) => {
                if (value === '' || value === null || value === undefined) {
                    return null;
                }
                const parsed = Number(value);
                if (!Number.isInteger(parsed) || parsed < 1) {
                    return 'Please select a valid substitute employee.';
                }
                return null;
            },
        },

        leaveRationale: {
            validate: (value) => {
                const text = typeof value === 'string' ? value : '';
                if (!text.trim() || text.length > MAX_RATIONALE_LENGTH) {
                    return 'A reason of at most 500 characters is required.';
                }
                return null;
            },
        },

        medicalDocuments: {
            validate: (value, values, context = {}) => {
                const isSickLeave = Number(values?.transactionTypesID) === SICK_LEAVE_TYPE_ID;
                const files = Array.isArray(value) ? value : [];
                const existingCount = Number(context.existingMedicalDocumentsCount || 0);
                const loadingExisting = Boolean(context.loadingMedicalDocuments);

                if (!isSickLeave) {
                    if (files.length > 0) {
                        return 'Medical documents are only permitted for sick leave.';
                    }
                    return null;
                }

                if (!loadingExisting && files.length === 0 && existingCount === 0) {
                    return 'Sick leave requires a medical document.';
                }

                return validateMedicalFileList(files, existingCount);
            },
        },
    },
};

const LEAVE_REQUEST_BACKEND_FIELD_MAP = {
    transactiontypesid: 'transactionTypesID',
    startdate: 'startDate',
    enddate: 'endDate',
    substituteemployeeid: 'substituteEmployeeId',
    leaverationale: 'leaveRationale',
    medicaldocuments: 'medicalDocuments',
};

const LEAVE_REQUEST_MESSAGE_MATCHERS = [
    {
        match: /request overlaps an existing active request/i,
        field: 'endDate',
    },
    {
        match: /end date must be on or after start date/i,
        field: 'endDate',
    },
    {
        match: /start date is required|start date is outside the supported range/i,
        field: 'startDate',
    },
    {
        match: /end date is required|end date is outside the supported range/i,
        field: 'endDate',
    },
    {
        match: /request dates are outside the supported range/i,
        resolveField: (_message, values) => {
            const start = parseStrictDateOnly(values?.startDate);
            const end = parseStrictDateOnly(values?.endDate);
            if (start && !isDateInYearRange(start)) return 'startDate';
            if (end && !isDateInYearRange(end)) return 'endDate';
            return 'startDate';
        },
    },
    {
        match: /a reason of at most 500 characters is required/i,
        field: 'leaveRationale',
    },
    {
        match: /unknown leave type|bonus leave must be granted|cannot change away from sick leave/i,
        field: 'transactionTypesID',
    },
    {
        match: /substitute must be an active colleague/i,
        field: 'substituteEmployeeId',
    },
    {
        match: /medical document/i,
        field: 'medicalDocuments',
    },
];

/**
 * Maps backend validation errors (ASP.NET Core ValidationProblemDetails and
 * RMS ApiError responses) to Leave Request form fields or a form-level banner.
 */
export const mapLeaveRequestServerError = (error, values = {}) =>
    mapBackendErrors(
        error,
        {
            fieldMap: LEAVE_REQUEST_BACKEND_FIELD_MAP,
            messageMatchers: LEAVE_REQUEST_MESSAGE_MATCHERS,
            fallbackMessage: 'Unable to submit leave request. Please try again.',
        },
        values
    );

/**
 * Pure submit coordinator used by tests and form handlers:
 * validates the full leave request form, blocks API invocation when invalid,
 * invokes the submit function when valid, and maps any backend error to state.
 */
export const executeValidatedLeaveRequestSubmit = async ({
    state,
    values,
    context = {},
    submitRequest,
}) => {
    const check = applyFormSubmit(state, leaveRequestValidationSchema, values, context);
    if (!check.isValid) {
        return {
            submitted: false,
            state: check.state,
            errors: check.errors,
        };
    }

    try {
        const response = await submitRequest(values);
        return {
            submitted: true,
            state: check.state,
            response,
        };
    } catch (error) {
        const mapped = mapLeaveRequestServerError(error, values);
        return {
            submitted: false,
            state: applyServerValidationErrors(check.state, mapped),
            serverMapped: mapped,
            error,
        };
    }
};
