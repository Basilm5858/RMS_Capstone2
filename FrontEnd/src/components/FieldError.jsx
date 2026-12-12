import React from 'react';
import { AlertCircle } from 'lucide-react';
import './FieldError.css';

const FieldError = ({ id, error, className = '' }) => {
    if (!error) return null;

    return (
        <div
            id={id}
            className={`field-error ${className}`.trim()}
            role="alert"
            aria-live="polite"
        >
            <AlertCircle size={14} className="field-error-icon" aria-hidden="true" />
            <span>{error}</span>
        </div>
    );
};

export default FieldError;
