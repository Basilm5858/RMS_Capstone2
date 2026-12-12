import React, { useState, useRef, useEffect } from 'react';
import { Calendar as CalendarIcon, ChevronLeft, ChevronRight } from 'lucide-react';
import './CustomDatePicker.css';
import { formatDateOnly, parseDateOnly } from '../utils/dateOnly';
import { parseStrictDateOnly } from '../validation/dateValidation';

const CustomDatePicker = ({
    value,
    onChange,
    onBlur,
    label,
    placeholder = "Select date",
    id,
    error,
    ariaDescribedBy,
}) => {
    const [isOpen, setIsOpen] = useState(false);
    const [viewSelection, setViewSelection] = useState(null);
    const isOpenRef = useRef(false);
    const onBlurRef = useRef(onBlur);
    const triggerRef = useRef(null);
    const parsedValue = value ? parseStrictDateOnly(value) : null;
    const viewDate = viewSelection && viewSelection.value === value
        ? viewSelection.date
        : (parsedValue ? parseDateOnly(value) : new Date());
    const containerRef = useRef(null);
    const isInvalid = Boolean(error);

    useEffect(() => {
        isOpenRef.current = isOpen;
    }, [isOpen]);

    useEffect(() => {
        onBlurRef.current = onBlur;
    }, [onBlur]);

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

    const daysInMonth = (month, year) => new Date(year, month + 1, 0).getDate();
    const firstDayOfMonth = (month, year) => new Date(year, month, 1).getDay();

    const handleDateSelect = (day) => {
        const selectedDate = new Date(viewDate.getFullYear(), viewDate.getMonth(), day);
        onChange(formatDateOnly(selectedDate));
        setIsOpen(false);
        triggerRef.current?.focus();
    };

    const handleContainerBlur = (event) => {
        if (!containerRef.current?.contains(event.relatedTarget)) {
            setIsOpen(false);
            onBlurRef.current?.();
        }
    };

    const changeMonth = (offset) => {
        setViewSelection({ value, date: new Date(viewDate.getFullYear(), viewDate.getMonth() + offset, 1) });
    };

    const monthNames = ["January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December"];

    const renderCalendar = () => {
        const month = viewDate.getMonth();
        const year = viewDate.getFullYear();
        const days = daysInMonth(month, year);
        const firstDay = firstDayOfMonth(month, year);
        const calendarDays = [];

        // Empty slots for previous month
        for (let i = 0; i < firstDay; i++) {
            calendarDays.push(<div key={`empty-${i}`} className="calendar-day empty"></div>);
        }

        // Days of current month
        for (let d = 1; d <= days; d++) {
            const isSelected = value === formatDateOnly(new Date(year, month, d));
            const isToday = new Date().toDateString() === new Date(year, month, d).toDateString();

            calendarDays.push(
                <button
                    type="button"
                    key={d}
                    className={`calendar-day ${isSelected ? 'selected' : ''} ${isToday ? 'today' : ''}`}
                    onClick={() => handleDateSelect(d)}
                    aria-label={formatDateOnly(new Date(year, month, d))}
                    aria-pressed={isSelected}
                >
                    {d}
                </button>
            );
        }

        return calendarDays;
    };

    const displayDate = parsedValue
        ? parseDateOnly(value).toLocaleDateString()
        : (value || placeholder);

    return (
        <div
            className="custom-datepicker-container"
            ref={containerRef}
            onBlur={handleContainerBlur}
            onKeyDown={(event) => {
                if (event.key === 'Escape') {
                    setIsOpen(false);
                    onBlur?.();
                }
            }}
        >
            {label && (
                <label className="custom-datepicker-label" htmlFor={id}>
                    {label}
                </label>
            )}

            <div className="custom-datepicker-wrapper">
                <button
                    ref={triggerRef}
                    id={id}
                    type="button"
                    className={`custom-datepicker-trigger ${isOpen ? 'active' : ''} ${isInvalid ? 'invalid' : ''}`.trim()}
                    onClick={() => {
                        setViewSelection(null);
                        setIsOpen(!isOpen);
                    }}
                    aria-label={label || placeholder}
                    aria-expanded={isOpen}
                    aria-invalid={isInvalid ? 'true' : undefined}
                    aria-describedby={ariaDescribedBy || undefined}
                >
                    <span className={`selected-date ${!value ? 'placeholder' : ''}`}>
                        {displayDate}
                    </span>
                    <CalendarIcon size={18} className="calendar-icon" />
                </button>

                {isOpen && (
                    <div className="calendar-popup">
                        <div className="calendar-header">
                            <button type="button" aria-label="Previous month" onClick={(e) => { e.stopPropagation(); changeMonth(-1); }} className="nav-btn"><ChevronLeft size={16} /></button>
                            <span className="month-year">{monthNames[viewDate.getMonth()]} {viewDate.getFullYear()}</span>
                            <button type="button" aria-label="Next month" onClick={(e) => { e.stopPropagation(); changeMonth(1); }} className="nav-btn"><ChevronRight size={16} /></button>
                        </div>
                        <div className="calendar-weekdays">
                            {['Su', 'Mo', 'Tu', 'We', 'Th', 'Fr', 'Sa'].map(d => <div key={d} className="weekday">{d}</div>)}
                        </div>
                        <div className="calendar-grid">
                            {renderCalendar()}
                        </div>
                    </div>
                )}
            </div>
        </div>
    );
};

export default CustomDatePicker;
