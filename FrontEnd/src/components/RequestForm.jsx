import React, { useState, useEffect, useRef } from 'react';
import { Upload, X, FileText, AlertCircle } from 'lucide-react';
import { useNotification } from '../context/useNotification';
import employeeService from '../services/employeeService';
import requestService from '../services/requestService';
import CustomSelect from './CustomSelect';
import CustomDatePicker from './CustomDatePicker';
import FieldError from './FieldError';
import './RequestForm.css';
import useEarlyValidation from '../validation/useEarlyValidation';
import {
    SICK_LEAVE_TYPE_ID,
    MAX_RATIONALE_LENGTH,
    leaveRequestValidationSchema,
    validateMedicalFileList,
    mapLeaveRequestServerError,
} from '../validation/leaveRequestValidation';
import {
    DEFAULT_OVERLAP_DEBOUNCE_MS,
    createInitialOverlapState,
    createOverlapChecker,
} from '../validation/leaveOverlapCheck';

// Format file size to human-readable
const formatFileSize = (bytes) => {
    if (bytes === 0) return '0 B';
    const k = 1024;
    const sizes = ['B', 'KB', 'MB', 'GB'];
    const i = Math.floor(Math.log(bytes) / Math.log(k));
    return parseFloat((bytes / Math.pow(k, i)).toFixed(1)) + ' ' + sizes[i];
};

const RequestForm = ({
    mode,
    request,
    onSubmit,
    onCancel,
    overlapDebounceMs = DEFAULT_OVERLAP_DEBOUNCE_MS,
}) => {
    const { showAlert } = useNotification();
    const excludeTransactionId = mode === 'edit' ? (request?.id ?? null) : null;
    const [formData, setFormData] = useState({
        transactionTypesID: request?.transactionTypesID || 2, // Default to Annual Leave
        startDate: request?.startDate?.split('T')[0] || '',
        endDate: request?.endDate?.split('T')[0] || '',
        substituteEmployeeId: request?.substituteEmployeeId || '',
        leaveRationale: request?.leaveRationale || '',
    });
    const formDataRef = useRef(formData);

    const [employees, setEmployees] = useState([]);
    const [loadingEmployees, setLoadingEmployees] = useState(false);
    const [submitting, setSubmitting] = useState(false);

    // Medical documents state
    const [medicalFiles, setMedicalFiles] = useState([]);
    const medicalFilesRef = useRef(medicalFiles);
    const [existingMedicalDocuments, setExistingMedicalDocuments] = useState([]);
    const existingMedicalDocumentsRef = useRef(existingMedicalDocuments);
    const [loadingMedicalDocuments, setLoadingMedicalDocuments] = useState(
        mode === 'edit' && request?.transactionTypesID === SICK_LEAVE_TYPE_ID
    );
    const loadingMedicalDocumentsRef = useRef(loadingMedicalDocuments);
    const [isDragging, setIsDragging] = useState(false);
    const fileInputRef = useRef(null);

    // Async overlap availability state
    const [overlapState, setOverlapState] = useState(createInitialOverlapState);
    const overlapStateRef = useRef(overlapState);
    const overlapCheckerRef = useRef(null);

    const {
        formError,
        handleFieldChange,
        handleFieldBlur,
        validateAll,
        revalidateField,
        setClientError,
        clearFields,
        applyServerError,
        getFieldAccessibilityProps,
    } = useEarlyValidation(leaveRequestValidationSchema);

    const isSickLeave = parseInt(formData.transactionTypesID, 10) === SICK_LEAVE_TYPE_ID;

    const getValidationContext = (
        existingCount = existingMedicalDocumentsRef.current.length,
        currentOverlapState = overlapStateRef.current
    ) => ({
        existingMedicalDocumentsCount: existingCount,
        loadingMedicalDocuments: loadingMedicalDocumentsRef.current,
        overlapState: currentOverlapState,
        excludeTransactionId,
    });

    const buildValidationValues = (data = formDataRef.current, files = medicalFilesRef.current) => ({
        ...data,
        medicalDocuments: files,
    });

    useEffect(() => {
        loadingMedicalDocumentsRef.current = loadingMedicalDocuments;
    }, [loadingMedicalDocuments]);

    useEffect(() => {
        const checker = createOverlapChecker({
            checkOverlap: (payload, options) => requestService.checkOverlap(payload, options),
            debounceMs: overlapDebounceMs,
            onStateChange: (nextOverlapState) => {
                overlapStateRef.current = nextOverlapState;
                setOverlapState(nextOverlapState);
                if (
                    nextOverlapState.status === 'overlap' ||
                    nextOverlapState.status === 'available' ||
                    nextOverlapState.status === 'error'
                ) {
                    revalidateField(
                        'endDate',
                        buildValidationValues(formDataRef.current, medicalFilesRef.current),
                        {
                            existingMedicalDocumentsCount: existingMedicalDocumentsRef.current.length,
                            loadingMedicalDocuments: loadingMedicalDocumentsRef.current,
                            overlapState: nextOverlapState,
                            excludeTransactionId,
                        }
                    );
                }
            },
        });
        overlapCheckerRef.current = checker;
        return () => {
            checker.dispose();
            if (overlapCheckerRef.current === checker) {
                overlapCheckerRef.current = null;
            }
        };
    }, [excludeTransactionId, overlapDebounceMs, revalidateField]);

    useEffect(() => {
        fetchEmployees();
    }, []);

    useEffect(() => {
        if (mode !== 'edit' || !request?.id || request.transactionTypesID !== SICK_LEAVE_TYPE_ID) return;
        let active = true;
        requestService.getMedicalDocuments(request.id)
            .then((items) => {
                if (active) {
                    existingMedicalDocumentsRef.current = items;
                    setExistingMedicalDocuments(items);
                }
            })
            .catch(() => { if (active) showAlert('Could not load existing medical documents', 'error'); })
            .finally(() => { if (active) setLoadingMedicalDocuments(false); });
        return () => { active = false; };
    }, [mode, request?.id, request?.transactionTypesID, showAlert]);

    const fetchEmployees = async () => {
        try {
            setLoadingEmployees(true);
            const data = await employeeService.getSubstitutes();
            setEmployees(data || []);
        } catch (error) {
            console.error('Error fetching employees:', error);
        } finally {
            setLoadingEmployees(false);
        }
    };

    const normalizeFieldValue = (name, value) => (
        name === 'transactionTypesID' || name === 'substituteEmployeeId'
            ? (value ? parseInt(value, 10) : '')
            : value
    );

    const handleChange = (e) => {
        const { name, value } = e.target;
        const normalizedValue = normalizeFieldValue(name, value);
        const nextFormData = {
            ...formDataRef.current,
            [name]: normalizedValue,
        };
        formDataRef.current = nextFormData;
        setFormData(nextFormData);
        handleFieldChange(name, buildValidationValues(nextFormData), getValidationContext());
    };

    const handleCustomChange = (name, value) => {
        const normalizedValue = normalizeFieldValue(name, value);
        const nextFormData = {
            ...formDataRef.current,
            [name]: normalizedValue,
        };

        let nextFiles = medicalFilesRef.current;
        if (name === 'transactionTypesID') {
            const nextIsSickLeave = parseInt(normalizedValue, 10) === SICK_LEAVE_TYPE_ID;
            if (!nextIsSickLeave && medicalFilesRef.current.length > 0) {
                nextFiles = [];
                medicalFilesRef.current = nextFiles;
                setMedicalFiles(nextFiles);
                if (fileInputRef.current) {
                    fileInputRef.current.value = '';
                }
            }
            if (!nextIsSickLeave) {
                clearFields(['medicalDocuments']);
            }
        }

        formDataRef.current = nextFormData;
        setFormData(nextFormData);

        if (name === 'startDate' || name === 'endDate') {
            const resetOverlap = createInitialOverlapState();
            overlapStateRef.current = resetOverlap;
            setOverlapState(resetOverlap);
            handleFieldChange(
                name,
                buildValidationValues(nextFormData, nextFiles),
                getValidationContext(existingMedicalDocumentsRef.current.length, resetOverlap)
            );
            overlapCheckerRef.current?.schedule({
                startDate: nextFormData.startDate,
                endDate: nextFormData.endDate,
                excludeTransactionId,
            });
            return;
        }

        handleFieldChange(name, buildValidationValues(nextFormData, nextFiles), getValidationContext());
    };

    const handleBlur = (fieldName) => {
        handleFieldBlur(fieldName, buildValidationValues(), getValidationContext());
    };

    // ── Medical File Handlers ──────────────────────────────────────
    const addFiles = (newFiles) => {
        const fileArray = Array.from(newFiles);
        const currentFiles = medicalFilesRef.current;
        const existingKeys = new Set(currentFiles.map((f) => `${f.name}-${f.size}`));
        const unique = fileArray.filter((f) => !existingKeys.has(`${f.name}-${f.size}`));
        const candidateFiles = [...currentFiles, ...unique];

        const fileError = validateMedicalFileList(candidateFiles, existingMedicalDocumentsRef.current.length);
        if (fileError) {
            setClientError('medicalDocuments', fileError);
            return;
        }

        medicalFilesRef.current = candidateFiles;
        setMedicalFiles(candidateFiles);
        handleFieldChange(
            'medicalDocuments',
            buildValidationValues(formDataRef.current, candidateFiles),
            getValidationContext()
        );
    };

    const handleFileSelect = (e) => {
        if (e.target.files?.length) {
            addFiles(e.target.files);
        }
        // Reset input so the same file can be re-selected if removed
        e.target.value = '';
    };

    const handleRemoveFile = (index) => {
        const nextFiles = medicalFilesRef.current.filter((_, i) => i !== index);
        medicalFilesRef.current = nextFiles;
        setMedicalFiles(nextFiles);
        handleFieldChange(
            'medicalDocuments',
            buildValidationValues(formDataRef.current, nextFiles),
            getValidationContext()
        );
    };

    const handleDragEnter = (e) => {
        e.preventDefault();
        e.stopPropagation();
        setIsDragging(true);
    };

    const handleDragLeave = (e) => {
        e.preventDefault();
        e.stopPropagation();
        // Only set false if we actually left the drop zone
        if (!e.currentTarget.contains(e.relatedTarget)) {
            setIsDragging(false);
        }
    };

    const handleDragOver = (e) => {
        e.preventDefault();
        e.stopPropagation();
    };

    const handleDrop = (e) => {
        e.preventDefault();
        e.stopPropagation();
        setIsDragging(false);
        if (e.dataTransfer.files?.length) {
            addFiles(e.dataTransfer.files);
        }
    };

    // ── Form Submission ────────────────────────────────────────────
    const handleSubmit = async (e) => {
        e.preventDefault();

        const validationValues = buildValidationValues();
        const { isValid } = validateAll(validationValues, getValidationContext());
        if (!isValid) {
            return;
        }

        setSubmitting(true);
        try {
            const currentFormData = formDataRef.current;
            const currentIsSickLeave = parseInt(currentFormData.transactionTypesID, 10) === SICK_LEAVE_TYPE_ID;
            const submitData = {
                ...currentFormData,
                substituteEmployeeId: currentFormData.substituteEmployeeId || null,
                ...(currentIsSickLeave && { medicalDocuments: medicalFilesRef.current }),
            };
            await onSubmit(submitData);
        } catch (error) {
            applyServerError(error, mapLeaveRequestServerError, validationValues);
        } finally {
            setSubmitting(false);
        }
    };

    const leaveTypeA11y = getFieldAccessibilityProps('transactionTypesID', 'request-leave-type-error');
    const medicalDocsA11y = getFieldAccessibilityProps('medicalDocuments', 'request-medical-documents-error');
    const startDateA11y = getFieldAccessibilityProps('startDate', 'request-start-date-error');
    const endDateA11y = getFieldAccessibilityProps('endDate', 'request-end-date-error');
    const substituteA11y = getFieldAccessibilityProps('substituteEmployeeId', 'request-substitute-error');
    const rationaleA11y = getFieldAccessibilityProps('leaveRationale', 'leaveRationale-error');
    const rationaleLength = formData.leaveRationale.length;

    return (
        <form onSubmit={handleSubmit} className="request-form" noValidate>
            <div className="form-group">
                <label className="label" htmlFor="request-leave-type">Leave Type *</label>
                <CustomSelect
                    id="request-leave-type"
                    value={formData.transactionTypesID}
                    onChange={(val) => handleCustomChange('transactionTypesID', val)}
                    onBlur={() => handleBlur('transactionTypesID')}
                    error={leaveTypeA11y.error}
                    ariaDescribedBy={leaveTypeA11y.ariaDescribedBy}
                    options={[
                        { value: 2, label: 'Annual Leave' },
                        { value: 1, label: 'Sick Leave' },
                        { value: 3, label: 'Half Day' },
                        { value: 5, label: 'Unpaid Leave' }
                    ]}
                />
                <FieldError id={leaveTypeA11y.errorId} error={leaveTypeA11y.error} />
            </div>

            {/* ── Medical Documents Upload (Sick Leave only) ── */}
            {isSickLeave && (
                <div className="form-group medical-upload-section">
                    <label className="label">
                        Medical Documents *
                        <span className="label-hint">Upload certificates, prescriptions, or medical reports</span>
                    </label>

                    {/* Drag & Drop Zone */}
                    <div
                        role="button"
                        tabIndex={0}
                        className={`upload-dropzone ${isDragging ? 'upload-dropzone-active' : ''} ${medicalDocsA11y.ariaInvalid ? 'upload-dropzone-invalid' : ''}`.trim()}
                        aria-invalid={medicalDocsA11y.ariaInvalid ? 'true' : undefined}
                        aria-describedby={medicalDocsA11y.ariaDescribedBy}
                        onDragEnter={handleDragEnter}
                        onDragLeave={handleDragLeave}
                        onDragOver={handleDragOver}
                        onDrop={handleDrop}
                        onClick={() => fileInputRef.current?.click()}
                        onKeyDown={(e) => {
                            if (e.key === 'Enter' || e.key === ' ') {
                                e.preventDefault();
                                fileInputRef.current?.click();
                            }
                        }}
                        onBlur={() => handleBlur('medicalDocuments')}
                    >
                        <input
                            ref={fileInputRef}
                            type="file"
                            multiple
                            accept=".pdf,.jpg,.jpeg,.png,.doc,.docx"
                            onChange={handleFileSelect}
                            className="upload-input-hidden"
                        />
                        <div className="upload-icon-wrapper">
                            <Upload size={22} />
                        </div>
                        <p className="upload-text">
                            <span className="upload-text-bold">Click to upload</span> or drag and drop
                        </p>
                        <p className="upload-hint">PDF, JPG, PNG, DOC up to 10MB each</p>
                    </div>

                    {/* File List */}
                    {existingMedicalDocuments.length > 0 && (
                        <div className="upload-file-list">
                            {existingMedicalDocuments.map((item) => (
                                <button key={item.id} type="button" className="upload-file-item"
                                    onClick={() => requestService.downloadMedicalDocument(request.id, item)}>
                                    <FileText size={16} /> {item.originalName} ({formatFileSize(item.sizeBytes)})
                                </button>
                            ))}
                        </div>
                    )}
                    {medicalFiles.length > 0 && (
                        <div className="upload-file-list">
                            {medicalFiles.map((file, index) => (
                                <div key={`${file.name}-${index}`} className="upload-file-item">
                                    <div className="upload-file-icon">
                                        <FileText size={16} />
                                    </div>
                                    <div className="upload-file-info">
                                        <span className="upload-file-name">{file.name}</span>
                                        <span className="upload-file-size">{formatFileSize(file.size)}</span>
                                    </div>
                                    <button
                                        type="button"
                                        className="upload-file-remove"
                                        onClick={(e) => {
                                            e.stopPropagation();
                                            handleRemoveFile(index);
                                        }}
                                        title="Remove file"
                                    >
                                        <X size={14} />
                                    </button>
                                </div>
                            ))}
                        </div>
                    )}

                    {/* Inline validation error or subtle pre-interaction hint */}
                    {medicalDocsA11y.error ? (
                        <FieldError id={medicalDocsA11y.errorId} error={medicalDocsA11y.error} />
                    ) : (
                        medicalFiles.length === 0 && existingMedicalDocuments.length === 0 && (
                            <div className="upload-required-hint">
                                <AlertCircle size={13} aria-hidden="true" />
                                <span>At least one medical document is required for Sick Leave</span>
                            </div>
                        )
                    )}
                </div>
            )}

            <div className="form-row">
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

                <div className="form-group">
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
                    {!endDateA11y.error && overlapState.status === 'checking' && (
                        <div className="field-checking-hint" aria-live="polite">
                            <span>Checking availability...</span>
                        </div>
                    )}
                </div>
            </div>

            <div className="form-group">
                <label className="label" htmlFor="request-substitute">Substitute Employee (Optional)</label>
                <CustomSelect
                    id="request-substitute"
                    value={formData.substituteEmployeeId}
                    onChange={(val) => handleCustomChange('substituteEmployeeId', val)}
                    onBlur={() => handleBlur('substituteEmployeeId')}
                    error={substituteA11y.error}
                    ariaDescribedBy={substituteA11y.ariaDescribedBy}
                    placeholder={loadingEmployees ? "Loading..." : "-- Select Substitute --"}
                    options={[
                        { value: '', label: '-- None --' },
                        ...employees.map(emp => ({
                            value: emp.id,
                            label: emp.name
                        }))
                    ]}
                />
                <FieldError id={substituteA11y.errorId} error={substituteA11y.error} />
                <small style={{ color: '#6B7280', fontSize: '0.75rem', marginTop: '4px', display: 'block' }}>
                    {loadingEmployees ? 'Loading employees...' : 'Select a colleague (non-manager) to cover your duties'}
                </small>
            </div>

            <div className="form-group">
                <div className="label-row">
                    <label htmlFor="leaveRationale" className="label mb-0">Reason for Leave *</label>
                    <span
                        className={`char-counter ${rationaleLength > MAX_RATIONALE_LENGTH ? 'char-counter-over' : ''}`.trim()}
                    >
                        {rationaleLength}/{MAX_RATIONALE_LENGTH}
                    </span>
                </div>
                <textarea
                    id="leaveRationale"
                    name="leaveRationale"
                    value={formData.leaveRationale}
                    onChange={handleChange}
                    onBlur={() => handleBlur('leaveRationale')}
                    className={`textarea ${rationaleA11y.ariaInvalid ? 'input-invalid' : ''}`.trim()}
                    rows={4}
                    placeholder="Please provide a reason for your leave request..."
                    aria-invalid={rationaleA11y.ariaInvalid ? 'true' : undefined}
                    aria-describedby={rationaleA11y.ariaDescribedBy}
                    required
                />
                <FieldError id={rationaleA11y.errorId} error={rationaleA11y.error} />
            </div>

            {formError && (
                <div className="form-error-banner" role="alert" aria-live="polite">
                    <AlertCircle size={16} className="form-error-banner-icon" aria-hidden="true" />
                    <span>{formError}</span>
                </div>
            )}

            <div className="form-actions">
                <button
                    type="button"
                    onClick={onCancel}
                    className="btn btn-secondary"
                    disabled={submitting}
                >
                    Cancel
                </button>
                <button
                    type="submit"
                    className="btn btn-primary"
                    disabled={submitting || loadingMedicalDocuments}
                >
                    {submitting ? 'Submitting...' : (mode === 'create' ? 'Create Request' : 'Update Request')}
                </button>
            </div>
        </form>
    );
};

export default RequestForm;
