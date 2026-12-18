import React, { useState, useEffect, useMemo } from 'react';
import { Calendar as CalendarIcon, ChevronLeft, ChevronRight, List, Grid, X } from 'lucide-react';
import apiClient from '../services/api';
import Card from '../components/Card';
import Loading from '../components/Loading';
import CustomSelect from '../components/CustomSelect';
import { formatDateOnly, parseDateOnly } from '../utils/dateOnly';
import { statusLabel, statusBadgeClass } from '../utils/status';

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];

function getMonthGridDays(monthDate) {
    const year = monthDate.getFullYear();
    const month = monthDate.getMonth();
    const firstDayOfMonth = new Date(year, month, 1);
    const lastDayOfMonth = new Date(year, month + 1, 0);

    const startGrid = new Date(firstDayOfMonth);
    startGrid.setDate(firstDayOfMonth.getDate() - firstDayOfMonth.getDay());

    const endGrid = new Date(lastDayOfMonth);
    endGrid.setDate(lastDayOfMonth.getDate() + (6 - lastDayOfMonth.getDay()));

    const days = [];
    const cursor = new Date(startGrid);
    while (cursor <= endGrid) {
        days.push({
            date: new Date(cursor),
            inCurrentMonth: cursor.getMonth() === month
        });
        cursor.setDate(cursor.getDate() + 1);
    }
    return days;
}

function itemCoversDay(item, dayDate) {
    const dayStart = new Date(dayDate.getFullYear(), dayDate.getMonth(), dayDate.getDate()).getTime();
    const start = new Date(item.startDate);
    const end = new Date(item.endDate);
    const itemStart = new Date(start.getFullYear(), start.getMonth(), start.getDate()).getTime();
    const itemEnd = new Date(end.getFullYear(), end.getMonth(), end.getDate()).getTime();
    return dayStart >= itemStart && dayStart <= itemEnd;
}

const LeaveCalendar = () => {
    const [currentMonth, setCurrentMonth] = useState(() => {
        const now = new Date();
        return new Date(now.getFullYear(), now.getMonth(), 1);
    });
    const [viewMode, setViewMode] = useState('month'); // 'month' | 'list'
    const [calendarData, setCalendarData] = useState({ scope: 'Personal', legend: [], items: [] });
    const [loading, setLoading] = useState(true);
    const [error, setError] = useState(null);
    const [selectedItem, setSelectedItem] = useState(null);

    const [filters, setFilters] = useState({
        employeeId: '',
        departmentId: '',
        transactionTypeId: '',
        statusId: '',
        includeCancelledOrRejected: false
    });

    useEffect(() => {
        loadCalendar();
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [currentMonth, filters]);

    const loadCalendar = async () => {
        try {
            setLoading(true);
            setError(null);

            const monthStart = new Date(currentMonth.getFullYear(), currentMonth.getMonth(), 1);
            const monthEnd = new Date(currentMonth.getFullYear(), currentMonth.getMonth() + 1, 0);

            const params = {
                startDate: formatDateOnly(monthStart),
                endDate: formatDateOnly(monthEnd),
                includeCancelledOrRejected: filters.includeCancelledOrRejected
            };
            if (filters.employeeId) params.employeeId = filters.employeeId;
            if (filters.departmentId) params.departmentId = filters.departmentId;
            if (filters.transactionTypeId) params.transactionTypeId = filters.transactionTypeId;
            if (filters.statusId) params.statusId = filters.statusId;

            const response = await apiClient.get('/dashboard/calendar', { params });
            setCalendarData(response.data || { scope: 'Personal', legend: [], items: [] });
        } catch (err) {
            setError(err.response?.data?.message || err.message || 'Failed to load calendar');
        } finally {
            setLoading(false);
        }
    };

    const gridDays = useMemo(() => getMonthGridDays(currentMonth), [currentMonth]);

    const employeeOptions = useMemo(() => {
        const map = new Map();
        for (const item of calendarData.items || []) {
            if (item.employeeId && !map.has(item.employeeId)) {
                map.set(item.employeeId, {
                    value: String(item.employeeId),
                    label: item.employeeName || `Employee #${item.employeeId}`
                });
            }
        }
        return [{ value: '', label: 'All Visible Employees' }, ...map.values()];
    }, [calendarData.items]);

    const departmentOptions = useMemo(() => {
        const map = new Map();
        for (const item of calendarData.items || []) {
            if (item.departmentId && item.departmentName && !map.has(item.departmentId)) {
                map.set(item.departmentId, {
                    value: String(item.departmentId),
                    label: item.departmentName
                });
            }
        }
        return [{ value: '', label: 'All Departments' }, ...map.values()];
    }, [calendarData.items]);

    const typeOptions = useMemo(() => {
        const base = [{ value: '', label: 'All Leave Types' }];
        for (const leg of calendarData.legend || []) {
            base.push({ value: String(leg.id), label: leg.name });
        }
        return base;
    }, [calendarData.legend]);

    const getEventStyle = (item) => {
        const isPending = item.statusId === 1 || item.statusId === 2;
        return {
            backgroundColor: item.leaveTypeColor || '#2563EB',
            color: '#FFFFFF',
            border: isPending ? '2px dashed #FEF08A' : '1px solid rgba(0,0,0,0.12)',
            opacity: isPending ? 0.92 : 1,
            borderRadius: '6px',
            padding: '0.2rem 0.4rem',
            fontSize: '0.75rem',
            cursor: 'pointer',
            textAlign: 'left',
            width: '100%',
            overflow: 'hidden',
            textOverflow: 'ellipsis',
            whiteSpace: 'nowrap'
        };
    };

    const monthLabel = currentMonth.toLocaleDateString(undefined, { month: 'long', year: 'numeric' });

    return (
        <div className="my-requests-page">
            <div className="page-header" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: '0.75rem' }}>
                <div>
                    <h1>Leave Calendar</h1>
                    <p style={{ color: '#6B7280', fontSize: '0.9rem' }}>
                        Scope: <strong>{calendarData.scope}</strong> • Solid = Approved, Dashed = Pending
                    </p>
                </div>
                <div style={{ display: 'flex', gap: '0.5rem', alignItems: 'center' }}>
                    <button
                        type="button"
                        className="btn btn-secondary btn-sm"
                        onClick={() => setCurrentMonth(new Date(currentMonth.getFullYear(), currentMonth.getMonth() - 1, 1))}
                    >
                        <ChevronRight size={16} /> Prev
                    </button>
                    <span style={{ fontWeight: 600, minWidth: '140px', textAlign: 'center' }}>{monthLabel}</span>
                    <button
                        type="button"
                        className="btn btn-secondary btn-sm"
                        onClick={() => setCurrentMonth(new Date(currentMonth.getFullYear(), currentMonth.getMonth() + 1, 1))}
                    >
                        Next <ChevronLeft size={16} />
                    </button>
                    <button
                        type="button"
                        className={`btn btn-sm ${viewMode === 'month' ? 'btn-primary' : 'btn-secondary'}`}
                        onClick={() => setViewMode('month')}
                    >
                        <Grid size={15} /> Month
                    </button>
                    <button
                        type="button"
                        className={`btn btn-sm ${viewMode === 'list' ? 'btn-primary' : 'btn-secondary'}`}
                        onClick={() => setViewMode('list')}
                    >
                        <List size={15} /> List
                    </button>
                </div>
            </div>

            {/* Dynamic Leave Type Legend */}
            <Card className="mb-3">
                <div style={{ display: 'flex', flexWrap: 'wrap', gap: '1rem', alignItems: 'center' }}>
                    <span style={{ fontWeight: 600, display: 'inline-flex', alignItems: 'center', gap: '0.35rem' }}>
                        <CalendarIcon size={16} /> Leave Types:
                    </span>
                    {(calendarData.legend || []).map((leg) => (
                        <span key={leg.id} style={{ display: 'inline-flex', alignItems: 'center', gap: '0.4rem', fontSize: '0.85rem' }}>
                            <span
                                style={{
                                    width: '12px',
                                    height: '12px',
                                    borderRadius: '3px',
                                    backgroundColor: leg.colorHex,
                                    display: 'inline-block'
                                }}
                            />
                            {leg.name}
                        </span>
                    ))}
                </div>
            </Card>

            {/* Filters */}
            <Card className="filters-card mb-3">
                <div className="filter-grid">
                    <div className="form-group">
                        <CustomSelect
                            label="Leave Type"
                            value={filters.transactionTypeId}
                            onChange={(val) => setFilters(prev => ({ ...prev, transactionTypeId: val }))}
                            options={typeOptions}
                        />
                    </div>
                    <div className="form-group">
                        <CustomSelect
                            label="Employee"
                            value={filters.employeeId}
                            onChange={(val) => setFilters(prev => ({ ...prev, employeeId: val }))}
                            options={employeeOptions}
                        />
                    </div>
                    <div className="form-group">
                        <CustomSelect
                            label="Department"
                            value={filters.departmentId}
                            onChange={(val) => setFilters(prev => ({ ...prev, departmentId: val }))}
                            options={departmentOptions}
                        />
                    </div>
                    <div className="form-group">
                        <CustomSelect
                            label="Status"
                            value={filters.statusId}
                            onChange={(val) => setFilters(prev => ({ ...prev, statusId: val }))}
                            options={[
                                { value: '', label: 'Active (Approved & Pending)' },
                                { value: '3', label: 'Approved' },
                                { value: '1', label: 'Pending' },
                                { value: '2', label: 'Pending HR' },
                                { value: '6', label: 'Cancelled' },
                                { value: '4', label: 'Rejected (Manager)' },
                                { value: '5', label: 'Rejected (HR)' }
                            ]}
                        />
                    </div>
                    <div className="form-group" style={{ display: 'flex', alignItems: 'flex-end' }}>
                        <label style={{ display: 'inline-flex', alignItems: 'center', gap: '0.4rem', fontSize: '0.85rem', cursor: 'pointer' }}>
                            <input
                                type="checkbox"
                                checked={filters.includeCancelledOrRejected}
                                onChange={(e) => setFilters(prev => ({ ...prev, includeCancelledOrRejected: e.target.checked }))}
                            />
                            Include Cancelled / Rejected
                        </label>
                    </div>
                </div>
            </Card>

            {error && (
                <div className="alert alert-error" style={{ marginBottom: '1rem' }}>
                    {error}
                </div>
            )}

            {loading ? (
                <Loading message="Loading leave calendar..." />
            ) : viewMode === 'month' ? (
                <Card>
                    <div style={{ display: 'grid', gridTemplateColumns: 'repeat(7, minmax(0, 1fr))', gap: '0.35rem', overflowX: 'auto' }}>
                        {WEEKDAYS.map((day) => (
                            <div key={day} style={{ fontWeight: 600, fontSize: '0.85rem', textAlign: 'center', padding: '0.4rem' }}>
                                {day}
                            </div>
                        ))}
                        {gridDays.map((cell) => {
                            const dayItems = (calendarData.items || []).filter((item) => itemCoversDay(item, cell.date));
                            return (
                                <div
                                    key={formatDateOnly(cell.date)}
                                    style={{
                                        minHeight: '95px',
                                        border: '1px solid #E5E7EB',
                                        borderRadius: '6px',
                                        padding: '0.35rem',
                                        backgroundColor: cell.inCurrentMonth ? '#FFFFFF' : '#F9FAFB',
                                        display: 'flex',
                                        flexDirection: 'column',
                                        gap: '0.25rem'
                                    }}
                                >
                                    <div style={{ fontSize: '0.78rem', fontWeight: 600, color: cell.inCurrentMonth ? '#111827' : '#9CA3AF' }}>
                                        {cell.date.getDate()}
                                    </div>
                                    {dayItems.map((item) => (
                                        <button
                                            key={`${item.transactionId}-${formatDateOnly(cell.date)}`}
                                            type="button"
                                            style={getEventStyle(item)}
                                            onClick={() => setSelectedItem(item)}
                                            title={`${item.employeeName} - ${item.leaveTypeName} (${item.statusName})`}
                                        >
                                            {item.employeeName}: {item.leaveTypeName}
                                        </button>
                                    ))}
                                </div>
                            );
                        })}
                    </div>
                </Card>
            ) : (
                <Card>
                    <div className="table-container">
                        <table className="table">
                            <thead>
                                <tr>
                                    <th>Employee</th>
                                    <th>Department</th>
                                    <th>Leave Type</th>
                                    <th>Start Date</th>
                                    <th>End Date</th>
                                    <th>Days</th>
                                    <th>Status</th>
                                </tr>
                            </thead>
                            <tbody>
                                {(calendarData.items || []).map((item) => (
                                    <tr key={item.transactionId} onClick={() => setSelectedItem(item)} style={{ cursor: 'pointer' }}>
                                        <td>{item.employeeName}</td>
                                        <td>{item.departmentName || 'N/A'}</td>
                                        <td>
                                            <span style={{ display: 'inline-flex', alignItems: 'center', gap: '0.4rem' }}>
                                                <span style={{ width: '10px', height: '10px', borderRadius: '50%', backgroundColor: item.leaveTypeColor }} />
                                                {item.leaveTypeName}
                                            </span>
                                        </td>
                                        <td>{new Date(item.startDate).toLocaleDateString()}</td>
                                        <td>{new Date(item.endDate).toLocaleDateString()}</td>
                                        <td>{item.totalDays}</td>
                                        <td>
                                            <span className={statusBadgeClass(item.statusId)}>
                                                {statusLabel(item.statusId, item.statusName)}
                                            </span>
                                        </td>
                                    </tr>
                                ))}
                            </tbody>
                        </table>
                    </div>
                </Card>
            )}

            {/* Event Details Modal */}
            {selectedItem && (
                <div className="modal-overlay" onClick={() => setSelectedItem(null)}>
                    <div className="modal-content" onClick={(e) => e.stopPropagation()}>
                        <div className="modal-header">
                            <h2>Leave Event Details</h2>
                            <button className="modal-close" onClick={() => setSelectedItem(null)}>
                                <X size={20} />
                            </button>
                        </div>
                        <div className="modal-body">
                            <p><strong>Employee:</strong> {selectedItem.employeeName}</p>
                            <p><strong>Department:</strong> {selectedItem.departmentName || 'N/A'}</p>
                            <p><strong>Leave Type:</strong> {selectedItem.leaveTypeName}</p>
                            <p><strong>Start Date:</strong> {new Date(selectedItem.startDate).toLocaleDateString()}</p>
                            <p><strong>End Date:</strong> {new Date(selectedItem.endDate).toLocaleDateString()}</p>
                            <p><strong>Total Leave Days:</strong> {selectedItem.totalDays}</p>
                            <p><strong>Status:</strong> {statusLabel(selectedItem.statusId, selectedItem.statusName)}</p>
                        </div>
                    </div>
                </div>
            )}
        </div>
    );
};

export default LeaveCalendar;