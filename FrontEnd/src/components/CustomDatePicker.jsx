import React, { useState, useRef, useEffect } from 'react';
import { Calendar as CalendarIcon, ChevronLeft, ChevronRight } from 'lucide-react';
import './CustomDatePicker.css';
import { formatDateOnly, parseDateOnly } from '../utils/dateOnly';
import { parseStrictDateOnly } from '../validation/dateValidation';

const MONTH_NAMES = [
    'January', 'February', 'March', 'April', 'May', 'June',
    'July', 'August', 'September', 'October', 'November', 'December',
];

const DEFAULT_MIN_YEAR = 1950;
const DEFAULT_MAX_YEAR = 2100;
const POPUP_ESTIMATED_HEIGHT = 290;

const shouldOpenUpward = (triggerEl) => {
    if (!triggerEl || typeof triggerEl.getBoundingClientRect !== 'function') {
        return false;
    }

    const triggerRect = triggerEl.getBoundingClientRect();
    let containerTop = 0;
    let containerBottom = typeof window !== 'undefined' ? window.innerHeight : 800;

    let parent = triggerEl.parentElement;
    while (parent && parent !== document.body && parent !== document.documentElement) {
        const style = typeof window !== 'undefined' && window.getComputedStyle
            ? window.getComputedStyle(parent)
            : null;
        const overflowY = style?.overflowY;
        if (overflowY === 'auto' || overflowY === 'scroll' || overflowY === 'hidden') {
            const parentRect = parent.getBoundingClientRect();
            containerTop = Math.max(containerTop, parentRect.top);
            containerBottom = Math.min(containerBottom, parentRect.bottom);
            break;
        }
        parent = parent.parentElement;
    }

    const spaceBelow = containerBottom - triggerRect.bottom;
    const spaceAbove = triggerRect.top - containerTop;

    return spaceBelow < POPUP_ESTIMATED_HEIGHT && spaceAbove > spaceBelow;
};

const buildYearOptions = (minYear, maxYear, includedYears) => {
    const currentYear = new Date().getFullYear();
    const baseMin = Number.isInteger(minYear) ? minYear : DEFAULT_MIN_YEAR;
    const baseMax = Number.isInteger(maxYear) ? maxYear : Math.max(DEFAULT_MAX_YEAR, currentYear + 10);

    let startYear = Math.min(baseMin, baseMax);
    let endYear = Math.max(baseMin, baseMax);

    for (const year of includedYears) {
        if (Number.isInteger(year)) {
            if (year < startYear) startYear = year;
            if (year > endYear) endYear = year;
        }
    }

    const years = [];
    for (let y = startYear; y <= endYear; y += 1) {
        years.push(y);
    }
    return years;
};

const CustomDatePicker = ({
    value,
    onChange,
    onBlur,
    label,
    placeholder = "Select date",
    id,
    error,
    ariaDescribedBy,
    disabled = false,
    minYear,
    maxYear,
    minDate = null,
}) => {
    const [isOpen, setIsOpen] = useState(false);
    const [openUpward, setOpenUpward] = useState(false);
    const [viewSelection, setViewSelection] = useState(null);
    const isOpenRef = useRef(false);
    const onBlurRef = useRef(onBlur);
    const triggerRef = useRef(null);
    const containerRef = useRef(null);

    const parsedValue = value ? parseStrictDateOnly(value) : null;
    const viewDate = viewSelection && viewSelection.value === value
        ? viewSelection.date
        : (parsedValue ? parseDateOnly(value) : new Date());
    const viewMonth = viewDate.getMonth();
    const viewYear = viewDate.getFullYear();
    const isInvalid = Boolean(error);
    const popupVisible = isOpen && !disabled;

    const yearOptions = buildYearOptions(minYear, maxYear, [viewYear, parsedValue?.year]);

    useEffect(() => {
        isOpenRef.current = popupVisible;
    }, [popupVisible]);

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
    if (disabled) return;

    const selectedDate = new Date(viewYear, viewMonth, day);

    if (minDate && selectedDate < parseDateOnly(minDate)) return;

    onChange(formatDateOnly(selectedDate));
    setIsOpen(false);
    triggerRef.current?.focus();
};

    const handleContainerBlur = (event) => {
        if (!containerRef.current?.contains(event.relatedTarget)) {
            setIsOpen(false);
            if (!disabled) {
                onBlurRef.current?.();
            }
        }
    };

    const changeMonth = (offset) => {
        if (disabled) return;
        setViewSelection({ value, date: new Date(viewYear, viewMonth + offset, 1) });
    };

    const handleMonthChange = (nextMonth) => {
        if (disabled || !Number.isInteger(nextMonth) || nextMonth < 0 || nextMonth > 11) return;
        setViewSelection({ value, date: new Date(viewYear, nextMonth, 1) });
    };

    const handleYearChange = (nextYear) => {
        if (disabled || !Number.isInteger(nextYear)) return;
        setViewSelection({ value, date: new Date(nextYear, viewMonth, 1) });
    };

    const renderCalendar = () => {
        const days = daysInMonth(viewMonth, viewYear);
        const firstDay = firstDayOfMonth(viewMonth, viewYear);
        const todayString = new Date().toDateString();

        const emptySlots = Array.from({ length: firstDay }, (_, index) => (
            <div key={`empty-${index}`} className="calendar-day empty"></div>
        ));

        const dayCells = Array.from({ length: days }, (_, index) => {
            const dayNumber = index + 1;
            const cellDate = new Date(viewYear, viewMonth, dayNumber);
            const isoDate = formatDateOnly(cellDate);
            const isSelected = value === isoDate;
            const isToday = todayString === cellDate.toDateString();
            const isBeforeMinDate = minDate && cellDate < parseDateOnly(minDate);

            return (
                <button
    type="button"
    key={dayNumber}
    className={`calendar-day ${isSelected ? 'selected' : ''} ${isToday ? 'today' : ''} ${isBeforeMinDate ? 'disabled' : ''}`}
    onClick={() => handleDateSelect(dayNumber)}
    disabled={disabled || isBeforeMinDate}
    aria-label={isoDate}
    aria-pressed={isSelected}
>
    {dayNumber}
</button>
            );
        });

        return [...emptySlots, ...dayCells];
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
                if (event.key === 'Escape' && popupVisible) {
                    event.stopPropagation();
                    setIsOpen(false);
                    triggerRef.current?.focus();
                    onBlurRef.current?.();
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
                    disabled={disabled}
                    className={`custom-datepicker-trigger ${popupVisible ? 'active' : ''} ${isInvalid ? 'invalid' : ''} ${disabled ? 'disabled' : ''}`.trim()}
                    onClick={() => {
                        if (disabled) return;
                        setViewSelection(null);
                        if (!isOpen) {
                            setOpenUpward(shouldOpenUpward(triggerRef.current));
                        }
                        setIsOpen(!isOpen);
                    }}
                    aria-label={label || placeholder}
                    aria-expanded={popupVisible}
                    aria-haspopup="dialog"
                    aria-invalid={isInvalid ? 'true' : undefined}
                    aria-describedby={ariaDescribedBy || undefined}
                >
                    <span className={`selected-date ${!value ? 'placeholder' : ''}`}>
                        {displayDate}
                    </span>
                    <CalendarIcon size={18} className="calendar-icon" aria-hidden="true" />
                </button>

                {popupVisible && (
                    <div
                        className={`calendar-popup ${openUpward ? 'calendar-popup-top' : ''}`.trim()}
                        role="dialog"
                        aria-label={label ? `${label} calendar` : 'Calendar'}
                    >
                        <div className="calendar-header">
                            <button
                                type="button"
                                aria-label="Previous month"
                                onClick={(e) => { e.stopPropagation(); changeMonth(-1); }}
                                className="nav-btn"
                                disabled={disabled}
                            >
                                <ChevronLeft size={16} aria-hidden="true" />
                            </button>

                            <div className="calendar-nav-selects">
                                <select
                                    className="calendar-select calendar-month-select"
                                    aria-label="Select month"
                                    value={viewMonth}
                                    disabled={disabled}
                                    onClick={(e) => e.stopPropagation()}
                                    onChange={(e) => handleMonthChange(Number(e.target.value))}
                                >
                                    {MONTH_NAMES.map((name, index) => (
                                        <option key={name} value={index}>
                                            {name}
                                        </option>
                                    ))}
                                </select>

                                <select
                                    className="calendar-select calendar-year-select"
                                    aria-label="Select year"
                                    value={viewYear}
                                    disabled={disabled}
                                    onClick={(e) => e.stopPropagation()}
                                    onChange={(e) => handleYearChange(Number(e.target.value))}
                                >
                                    {yearOptions.map((yearOption) => (
                                        <option key={yearOption} value={yearOption}>
                                            {yearOption}
                                        </option>
                                    ))}
                                </select>
                            </div>

                            <span className="month-year sr-only" aria-live="polite">
                                {MONTH_NAMES[viewMonth]} {viewYear}
                            </span>

                            <button
                                type="button"
                                aria-label="Next month"
                                onClick={(e) => { e.stopPropagation(); changeMonth(1); }}
                                className="nav-btn"
                                disabled={disabled}
                            >
                                <ChevronRight size={16} aria-hidden="true" />
                            </button>
                        </div>
                        <div className="calendar-weekdays">
                            {['Su', 'Mo', 'Tu', 'We', 'Th', 'Fr', 'Sa'].map((d) => (
                                <div key={d} className="weekday">{d}</div>
                            ))}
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
