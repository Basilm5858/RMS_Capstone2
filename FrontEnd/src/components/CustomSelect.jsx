import React, { useState, useRef, useEffect } from 'react';
import { ChevronDown, Check } from 'lucide-react';
import './CustomSelect.css';

const CustomSelect = ({
    options = [],
    value,
    onChange,
    onBlur,
    placeholder = "Select option",
    label,
    className = "",
    id,
    error,
    ariaDescribedBy,
    disabled = false,
}) => {
    const [isOpen, setIsOpen] = useState(false);
    const isOpenRef = useRef(false);
    const onBlurRef = useRef(onBlur);
    const triggerRef = useRef(null);
    const containerRef = useRef(null);
    const isInvalid = Boolean(error);

    useEffect(() => {
        isOpenRef.current = isOpen;
    }, [isOpen]);

    useEffect(() => {
        onBlurRef.current = onBlur;
    }, [onBlur]);

    // Close when clicking outside
    useEffect(() => {
        const handleClickOutside = (event) => {
            if (containerRef.current && !containerRef.current.contains(event.target)) {
                const wasOpen = isOpenRef.current;
                const hadFocusInside = containerRef.current.contains(document.activeElement);
                setIsOpen(false);
                if (wasOpen && !hadFocusInside) {
                    onBlurRef.current?.();
                }
            }
        };
        document.addEventListener('mousedown', handleClickOutside);
        return () => document.removeEventListener('mousedown', handleClickOutside);
    }, []);

    const handleSelect = (optionValue) => {
        onChange(optionValue);
        setIsOpen(false);
        triggerRef.current?.focus();
    };

    const handleContainerBlur = (event) => {
        if (!containerRef.current?.contains(event.relatedTarget)) {
            setIsOpen(false);
            onBlurRef.current?.();
        }
    };

    const selectedOption = options.find(opt =>
        (typeof opt === 'object' ? opt.value : opt) === value
    );

    const displayValue = selectedOption
        ? (typeof selectedOption === 'object' ? selectedOption.label : selectedOption)
        : placeholder;

    return (
        <div
            className={`custom-select-container ${className}`}
            ref={containerRef}
            onBlur={handleContainerBlur}
            onKeyDown={(event) => {
                if (event.key === 'Escape') {
                    setIsOpen(false);
                    onBlur?.();
                }
            }}
        >
            {label && <label className="custom-select-label" htmlFor={id}>{label}</label>}

            <div className="custom-select-wrapper">
                <button
                    ref={triggerRef}
                    id={id}
                    type="button"
                    disabled={disabled}
                    className={`custom-select-trigger ${isOpen ? 'active' : ''} ${isInvalid ? 'invalid' : ''}`.trim()}
                    onClick={() => {
                        if (!disabled) setIsOpen(!isOpen);
                    }}
                    aria-label={label || placeholder}
                    aria-expanded={isOpen}
                    aria-haspopup="true"
                    aria-invalid={isInvalid ? 'true' : undefined}
                    aria-describedby={ariaDescribedBy || undefined}
                >
                    <span className={`selected-text ${!selectedOption ? 'placeholder' : ''}`}>
                        {displayValue}
                    </span>
                    <ChevronDown size={18} className={`select-chevron ${isOpen ? 'rotate' : ''}`} />
                </button>

                {isOpen && (
                    <div className="custom-select-dropdown">
                        {options.map((option, index) => {
                            const optValue = typeof option === 'object' ? option.value : option;
                            const optLabel = typeof option === 'object' ? option.label : option;
                            const isSelected = optValue === value;

                            return (
                                <button
                                    type="button"
                                    key={index}
                                    className={`custom-select-option ${isSelected ? 'selected' : ''}`}
                                    onClick={() => handleSelect(optValue)}
                                    aria-pressed={isSelected}
                                >
                                    <span>{optLabel}</span>
                                    {isSelected && <Check size={16} className="check-icon" />}
                                </button>
                            );
                        })}
                    </div>
                )}
            </div>
        </div>
    );
};

export default CustomSelect;
