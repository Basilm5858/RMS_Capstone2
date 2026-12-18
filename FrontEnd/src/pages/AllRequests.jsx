import React, { useState, useEffect, useMemo } from 'react';
import { Eye, CheckCircle, XCircle, AlertCircle, X, Filter, SlidersHorizontal } from 'lucide-react';
import transactionService from '../services/transactionService';
import requestService from '../services/requestService';
import { useAuth } from '../context/useAuth';
import { useNotification } from '../context/useNotification';
import Card from '../components/Card';
import Loading from '../components/Loading';
import CustomSelect from '../components/CustomSelect';
import CustomDatePicker from '../components/CustomDatePicker';
import QuickInsightsPopover from '../components/QuickInsightsPopover';
import './MyRequests.css';
import { overlapsDateRange } from '../utils/dateRange';
import {
    statusLabel,
    statusFilterOptions,
    matchesStatusFilter,
    statusBadgeClass,
    PRIORITY_LEVELS,
    priorityBadgeStyle,
    compareRequestsByPriority
} from '../utils/status';

const normalizeStatus = (raw) => {
    if (!raw) return 'Unknown';
    const map = {
        'pending': 'Pending',
        'pending hr': 'Pending HR',
        'approved by hr': 'Approved',
        'rejected by manager': 'Rejected',
        'rejected by hr': 'Rejected',
        'cancelled by employee': 'Cancelled',
    };
    return map[raw.toLowerCase()] ?? raw;
};

const AllRequests = () => {
    const { user } = useAuth();
    const { showAlert, showConfirm, showPrompt } = useNotification();
    const [requests, setRequests] = useState([]);
    const [loading, setLoading] = useState(true);
    const [error, setError] = useState(null);
    const [showModal, setShowModal] = useState(false);
    const [selectedRequest, setSelectedRequest] = useState(null);
    const [sortBy, setSortBy] = useState('priority');

    const [filters, setFilters] = useState({
        status: '',
        priority: '',
        employee: '',
        department: '',
        type: '',
        startDate: '',
        endDate: '',
        submittedFrom: ''
    });

    useEffect(() => {
        fetchRequests();
    }, []);

    const fetchRequests = async () => {
        try {
            setLoading(true);
            setError(null);
            const data = await transactionService.getAllRequests();
            setRequests(data || []);
        } catch (error) {
            console.error('Error fetching all requests:', error);
            setError(error.response?.data?.message || error.message || 'Failed to load requests');
        } finally {
            setLoading(false);
        }
    };

    const filteredRequests = useMemo(() => {
        let filtered = [...requests];

        if (filters.status) {
            filtered = filtered.filter(req => matchesStatusFilter(req.statusID, filters.status));
        }

        if (filters.priority) {
            filtered = filtered.filter(req => req.priorityLevel === filters.priority);
        }

        if (filters.employee) {
            filtered = filtered.filter(req =>
                req.employeeName?.toLowerCase().includes(filters.employee.toLowerCase())
            );
        }

        if (filters.department) {
            filtered = filtered.filter(req => req.departmentName === filters.department);
        }

        if (filters.type) {
            filtered = filtered.filter(req => req.transactionTypeName === filters.type);
        }

        if (filters.startDate || filters.endDate) {
            filtered = filtered.filter(req => overlapsDateRange(req, filters.startDate, filters.endDate));
        }

        if (filters.submittedFrom) {
            const fromTime = new Date(filters.submittedFrom).setHours(0, 0, 0, 0);
            filtered = filtered.filter(req => new Date(req.creationDate).getTime() >= fromTime);
        }

        filtered.sort((a, b) => compareRequestsByPriority(a, b, sortBy));
        return filtered;
    }, [requests, filters, sortBy]);

    const handleFilterChange = (key, value) => {
        setFilters(prev => ({ ...prev, [key]: value }));
    };

    const clearFilters = () => {
        setFilters({
            status: '',
            priority: '',
            employee: '',
            department: '',
            type: '',
            startDate: '',
            endDate: '',
            submittedFrom: ''
        });
        setSortBy('priority');
    };

    const handleAdjustPriority = async (request) => {
        const chosenLevel = await showPrompt(
            `Enter priority level (${PRIORITY_LEVELS.join(', ')}):`,
            request.priorityLevel || 'Normal'
        );
        if (!chosenLevel) return;

        const reason = await showPrompt('Enter reason for manual priority adjustment:');
        if (!reason || !reason.trim()) {
            showAlert('A reason is required to adjust priority manually.', 'error');
            return;
        }

        try {
            await requestService.setPriority(request.id, chosenLevel.trim(), reason.trim());
            fetchRequests();
        } catch (err) {
            showAlert('Error updating priority: ' + (err.response?.data?.message || err.message), 'error');
        }
    };

    const handleApprove = async (request) => {
        const confirmed = await showConfirm('Are you sure you want to approve this request?');
        if (confirmed) {
            try {
                await transactionService.approve(request.id, 'Approved by HR');
                fetchRequests();
            } catch (error) {
                showAlert('Error approving request: ' + (error.response?.data?.message || error.message), 'error');
            }
        }
    };

    const handleReject = async (request) => {
        const reason = await showPrompt('Please provide a reason for rejection:', 'Reject Request');
        if (reason) {
            try {
                await transactionService.reject(request.id, reason);
                fetchRequests();
            } catch (error) {
                showAlert('Error rejecting request: ' + (error.response?.data?.message || error.message), 'error');
            }
        }
    };

    const handleView = (request) => {
        setSelectedRequest(request);
        setShowModal(true);
    };

    if (loading) {
        return <Loading message="Loading all requests..." />;
    }

    const uniqueStatuses = statusFilterOptions(requests);
    const uniqueDepartments = [...new Set(requests.map(r => r.departmentName))].filter(Boolean);
    const uniqueTypes = [...new Set(requests.map(r => r.transactionTypeName))].filter(Boolean);

    return (
        <div className="my-requests-page">
            <div className="page-header">
                <h1>All Requests {filteredRequests.length > 0 && `(${filteredRequests.length})`}</h1>
            </div>

            {error && (
                <div className="alert alert-error" style={{ marginBottom: '1rem' }}>
                    <AlertCircle size={20} style={{ marginRight: '0.5rem' }} />
                    <div>
                        <strong>Error:</strong> {error}
                        <button className="btn btn-sm" onClick={fetchRequests} style={{ marginLeft: '1rem' }}>
                            Retry
                        </button>
                    </div>
                </div>
            )}

            <Card className="filters-card mb-3">
                <div className="filters-header">
                    <Filter size={20} />
                    <h3>Filters & Sorting</h3>
                    <button className="btn btn-sm btn-secondary" onClick={clearFilters} style={{ marginLeft: 'auto' }}>
                        Clear All
                    </button>
                </div>
                <div className="filter-grid">
                    <div className="form-group">
                        <label className="label">Employee Name</label>
                        <input
                            type="text"
                            className="input"
                            placeholder="Search by name..."
                            value={filters.employee}
                            onChange={(e) => handleFilterChange('employee', e.target.value)}
                        />
                    </div>

                    <div className="form-group">
                        <CustomSelect
                            label="Department"
                            value={filters.department}
                            onChange={(val) => handleFilterChange('department', val)}
                            options={[
                                { value: '', label: 'All Departments' },
                                ...uniqueDepartments.map(d => ({ value: d, label: d }))
                            ]}
                        />
                    </div>

                    <div className="form-group">
                        <CustomSelect
                            label="Priority"
                            value={filters.priority}
                            onChange={(val) => handleFilterChange('priority', val)}
                            options={[
                                { value: '', label: 'All Priorities' },
                                ...PRIORITY_LEVELS.map(level => ({ value: level, label: level }))
                            ]}
                        />
                    </div>

                    <div className="form-group">
                        <CustomSelect
                            label="Sort Pending By"
                            value={sortBy}
                            onChange={(val) => setSortBy(val || 'priority')}
                            options={[
                                { value: 'priority', label: 'Priority (Urgent First)' },
                                { value: 'submissionDate', label: 'Submission Date (Oldest First)' }
                            ]}
                        />
                    </div>

                    <div className="form-group">
                        <CustomSelect
                            label="Status"
                            value={filters.status}
                            onChange={(val) => handleFilterChange('status', val)}
                            options={[
                                { value: '', label: 'All Statuses' },
                                ...uniqueStatuses
                            ]}
                        />
                    </div>

                    <div className="form-group">
                        <CustomSelect
                            label="Request Type"
                            value={filters.type}
                            onChange={(val) => handleFilterChange('type', val)}
                            options={[
                                { value: '', label: 'All Types' },
                                ...uniqueTypes.map(t => ({ value: t, label: t }))
                            ]}
                        />
                    </div>

                    <div className="form-group">
                        <CustomDatePicker
                            label="Submitted From"
                            value={filters.submittedFrom}
                            onChange={(val) => handleFilterChange('submittedFrom', val)}
                        />
                    </div>

                    <div className="form-group">
                        <CustomDatePicker
                            label="Start Date From"
                            value={filters.startDate}
                            onChange={(val) => handleFilterChange('startDate', val)}
                        />
                    </div>

                    <div className="form-group">
                        <CustomDatePicker
                            label="End Date To"
                            value={filters.endDate}
                            onChange={(val) => handleFilterChange('endDate', val)}
                        />
                    </div>
                </div>
            </Card>

            <Card className="table-card">
                {filteredRequests.length === 0 ? (
                    <div style={{ padding: '2rem', textAlign: 'center', color: '#6B7280' }}>
                        <p>No requests found matching your filters.</p>
                    </div>
                ) : (
                    <div className="table-container">
                        <table className="table">
                            <thead>
                                <tr>
                                    <th>ID</th>
                                    <th>Employee</th>
                                    <th>Department</th>
                                    <th>Type</th>
                                    <th>Priority</th>
                                    <th>Start Date</th>
                                    <th>End Date</th>
                                    <th>Days</th>
                                    <th>Status</th>
                                    <th>Actions</th>
                                </tr>
                            </thead>
                            <tbody>
                                {filteredRequests.map((request) => (
                                    <tr key={request.id}>
                                        <td>{request.id}</td>
                                        <td>
                                            <QuickInsightsPopover
                                                employeeId={request.employeeId}
                                                employeeName={request.employeeName}
                                                request={request}
                                                allRequests={requests}
                                            />
                                        </td>
                                        <td>{request.departmentName || 'N/A'}</td>
                                        <td>{request.transactionTypeName}</td>
                                        <td>
                                            <div>
                                                <span
                                                    className="badge"
                                                    style={priorityBadgeStyle(request.priorityLevel)}
                                                    title={request.priorityReason}
                                                >
                                                    {request.priorityLevel || 'Normal'}
                                                </span>
                                                {request.priorityReason && (
                                                    <div style={{ fontSize: '0.75rem', color: '#6B7280', marginTop: '0.2rem' }}>
                                                        {request.priorityReason}
                                                    </div>
                                                )}
                                            </div>
                                        </td>
                                        <td>
                                            <span className="date-cell">
                                                {new Date(request.startDate).toLocaleDateString()}
                                            </span>
                                        </td>
                                        <td>
                                            <span className="date-cell">
                                                {new Date(request.endDate).toLocaleDateString()}
                                            </span>
                                        </td>
                                        <td>
                                            <span className="days-count">
                                                {request.calculatedDays}
                                            </span>
                                        </td>
                                        <td>
                                            <span className={statusBadgeClass(request.statusID)}>
                                                {statusLabel(request.statusID, normalizeStatus(request.statusName))}
                                            </span>
                                        </td>
                                        <td>
                                            <div className="action-buttons">
                                                <button
                                                    className="btn-icon btn-view"
                                                    onClick={() => handleView(request)}
                                                    title="View Details"
                                                >
                                                    <Eye size={16} />
                                                </button>
                                                {[1, 2].includes(request.statusID) && request.employeeId !== user?.id && (
                                                    <>
                                                        <button
                                                            className="btn-icon"
                                                            onClick={() => handleAdjustPriority(request)}
                                                            title="Adjust Priority"
                                                        >
                                                            <SlidersHorizontal size={16} />
                                                        </button>
                                                        <button
                                                            className="btn-icon"
                                                            onClick={() => handleApprove(request)}
                                                            title="Approve Request"
                                                        >
                                                            <CheckCircle size={16} color="#66BB6A" />
                                                        </button>
                                                        <button
                                                            className="btn-icon btn-cancel"
                                                            onClick={() => handleReject(request)}
                                                            title="Reject Request"
                                                        >
                                                            <XCircle size={16} />
                                                        </button>
                                                    </>
                                                )}
                                            </div>
                                        </td>
                                    </tr>
                                ))}
                            </tbody>
                        </table>
                    </div>
                )}
            </Card>

            {showModal && selectedRequest && (
                <div className="modal-overlay" onClick={() => setShowModal(false)}>
                    <div className="modal-content" onClick={(e) => e.stopPropagation()}>
                        <div className="modal-header">
                            <h2>Request Details</h2>
                            <button className="modal-close" onClick={() => setShowModal(false)}>
                                <X size={20} />
                            </button>
                        </div>
                        <div className="modal-body">
                            <div className="request-details">
                                <p><strong>ID:</strong> {selectedRequest.id}</p>
                                <p><strong>Employee:</strong> {selectedRequest.employeeName}</p>
                                <p><strong>Department:</strong> {selectedRequest.departmentName || 'N/A'}</p>
                                <p><strong>Type:</strong> {selectedRequest.transactionTypeName}</p>
                                <p><strong>Priority:</strong> {selectedRequest.priorityLevel || 'Normal'} (Score: {selectedRequest.priorityScore ?? 0})</p>
                                <p><strong>Priority Reason:</strong> {selectedRequest.priorityReason || 'Standard Request'}</p>
                                <p><strong>Start Date:</strong> {new Date(selectedRequest.startDate).toLocaleDateString()}</p>
                                <p><strong>End Date:</strong> {new Date(selectedRequest.endDate).toLocaleDateString()}</p>
                                <p><strong>Days:</strong> {selectedRequest.calculatedDays}</p>
                                <p><strong>Status:</strong> {statusLabel(selectedRequest.statusID, normalizeStatus(selectedRequest.statusName))}</p>
                                {selectedRequest.leaveRationale && (
                                    <p><strong>Rationale:</strong> {selectedRequest.leaveRationale}</p>
                                )}
                                {selectedRequest.substituteEmployeeName && (
                                    <p><strong>Substitute:</strong> {selectedRequest.substituteEmployeeName}</p>
                                )}
                                {selectedRequest.responseMessage && (
                                    <p><strong>Response:</strong> {selectedRequest.responseMessage}</p>
                                )}
                                {selectedRequest.responseDate && (
                                    <p><strong>Response Date:</strong> {new Date(selectedRequest.responseDate).toLocaleDateString()}</p>
                                )}
                            </div>
                        </div>
                    </div>
                </div>
            )}
        </div>
    );
};

export default AllRequests;